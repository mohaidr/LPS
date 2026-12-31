using FluentValidation;
using LPS.UI.Common.DTOs;
using LPS.UI.Common.Options;
using LPS.UI.Core.Web;
using LPS.UI.Core.Web.Models;
using LPS.UI.Core.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Apis.Middleware;
using Microsoft.AspNetCore.Http;
using FluentValidation.Results;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using LPS.UI.Core.Web.Controllers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Hosting;
using Moq;
using Moq.Protected;
using System.Net;
using System.Diagnostics;
using System.Text;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LPS.Domain.LPSSession;
using Microsoft.Extensions.Configuration;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.LPSClients.Certificates;
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using DomainHttpRequest = LPS.Domain.HttpRequest;

namespace LPS.UnitTest;

public class WorkspaceServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"lps-workspace-tests-{Guid.NewGuid():N}");

    private WorkspaceOptions Options => new(_directory, Path.Combine(_directory, "missing-runner.dll"));
    private WorkspaceMetadataStore? _metadata;
    private WorkspaceMetadataStore Metadata => _metadata ??= new(Options);

    [Fact]
    public async Task Assistant_RelaysOnlyExplicitJsonToTheFixedWebsiteWithoutForwardingBrowserHeaders()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        string? outgoing = null;
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (message, token) =>
            {
                Assert.Equal(HttpMethod.Post, message.Method);
                Assert.Equal("https://lpsload.io/docs-chat.php", message.RequestUri!.AbsoluteUri);
                Assert.Equal("application/json", message.Content!.Headers.ContentType!.MediaType);
                Assert.Empty(message.Headers);
                Assert.True(token.CanBeCanceled);
                outgoing = await message.Content.ReadAsStringAsync(token);
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"answer\":\"A plan\",\"sources\":[]}") };
            });
        using var client = new HttpClient(handler.Object, disposeHandler: false);
        var request = JsonSerializer.Deserialize<AskWorkspaceAssistantRequest>(
            """{"question":"Explain captures","context":[{"role":"user","content":"Previous"},{"role":"assistant","content":"Answer"}],"resultFile":{"name":"results.json","data":{"count":3,"label":"\u00e9"}},"url":"https://must-not-be-used.test","planId":"must-not-be-read"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var service = new WorkspaceAssistantService(client, NullLogger<WorkspaceAssistantService>.Instance);
        var controller = new WorkspaceAssistantController(service);
        var result = Assert.IsType<OkObjectResult>(await controller.Ask(request, CancellationToken.None));
        Assert.Equal("A plan", Assert.IsType<JsonElement>(result.Value).GetProperty("answer").GetString());
        using var payload = JsonDocument.Parse(outgoing!);
        Assert.Equal(new[] { "question", "context", "resultFile" }, payload.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal("Explain captures", payload.RootElement.GetProperty("question").GetString());
        Assert.Equal(2, payload.RootElement.GetProperty("context").GetArrayLength());
        Assert.Equal("\u00e9", payload.RootElement.GetProperty("resultFile").GetProperty("data").GetProperty("label").GetString());
        Assert.Contains("\u00e9", outgoing);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(429, "Hourly question limit reached.")]
    [InlineData(503, "The documentation assistant is not configured yet.")]
    public async Task Assistant_PreservesUpstreamErrorsAsProblemsWithoutRetrying(int status, string error)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(new { error })) });
        using var client = new HttpClient(handler.Object, disposeHandler: false);
        var controller = new WorkspaceAssistantController(new WorkspaceAssistantService(client, NullLogger<WorkspaceAssistantService>.Instance));
        var result = Assert.IsType<ObjectResult>(await controller.Ask(new("Question"), CancellationToken.None));
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(error, Assert.IsType<ProblemDetails>(result.Value).Title);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public async Task Assistant_QuestionLimitCountsUtf8BytesBeforeSending(int characters, bool accepted)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"answer\":\"Answer\"}") });
        using var client = new HttpClient(handler.Object, disposeHandler: false);
        var service = new WorkspaceAssistantService(client, NullLogger<WorkspaceAssistantService>.Instance);
        var request = new AskWorkspaceAssistantRequest(new string('\u00e9', characters));
        if (accepted) Assert.Equal(200, (await service.AskAsync(request, CancellationToken.None)).StatusCode);
        else await Assert.ThrowsAsync<ArgumentException>(() => service.AskAsync(request, CancellationToken.None));
        handler.Protected().Verify("SendAsync", accepted ? Times.Once() : Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Assistant_AttachmentLimitAcceptsExactly256KiBAndRejectsOneMoreByte(int extra, bool accepted)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"answer\":\"Answer\"}") });
        using var client = new HttpClient(handler.Object, disposeHandler: false);
        var service = new WorkspaceAssistantService(client, NullLogger<WorkspaceAssistantService>.Instance);
        var data = JsonSerializer.SerializeToElement(new { value = new string('x', WorkspaceAssistantLimits.AttachmentBytes - """{"value":""}""".Length + extra) });
        var request = new AskWorkspaceAssistantRequest("Question", ResultFile: new("results.json", data));
        if (accepted) await service.AskAsync(request, CancellationToken.None);
        else await Assert.ThrowsAsync<ArgumentException>(() => service.AskAsync(request, CancellationToken.None));
        handler.Protected().Verify("SendAsync", accepted ? Times.Once() : Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("partial-context")]
    [InlineData("wrong-role")]
    [InlineData("large-context")]
    [InlineData("filename")]
    [InlineData("result-data")]
    public async Task Assistant_RejectsInvalidExplicitInputBeforeAnyOutgoingRequest(string invalid)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        using var client = new HttpClient(handler.Object, disposeHandler: false);
        var service = new WorkspaceAssistantService(client, NullLogger<WorkspaceAssistantService>.Instance);
        var request = invalid switch
        {
            "empty" => new AskWorkspaceAssistantRequest(" "),
            "partial-context" => new("Question", [new("user", "Partial")]),
            "wrong-role" => new("Question", [new("assistant", "Wrong"), new("user", "Wrong")]),
            "large-context" => new("Question", Enumerable.Range(0, 20).Select(index =>
                new WorkspaceAssistantMessage(index % 2 == 0 ? "user" : "assistant", new string('x', index % 2 == 0 ? 1000 : 12000))).ToArray()),
            "filename" => new("Question", ResultFile: new("..\\results.json", JsonSerializer.SerializeToElement(new { count = 1 }))),
            _ => new("Question", ResultFile: new("results.json", JsonSerializer.SerializeToElement("not an object")))
        };
        await Assert.ThrowsAsync<ArgumentException>(() => service.AskAsync(request, CancellationToken.None));
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Assistant_BoundsResponsesWithoutTrustingContentLength(int extra)
    {
        const string empty = """{"answer":"Answer","padding":""}""";
        var body = empty.Insert(empty.Length - 2, new string('x', WorkspaceAssistantLimits.ResponseBytes - empty.Length + extra));
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new AssistantResponseStream(Encoding.UTF8.GetBytes(body))) });
        using var client = new HttpClient(handler.Object, disposeHandler: false);
        var service = new WorkspaceAssistantService(client, NullLogger<WorkspaceAssistantService>.Instance);
        if (extra == 0) Assert.Equal("Answer", (await service.AskAsync(new("Question"), CancellationToken.None)).Body.GetProperty("answer").GetString());
        else await Assert.ThrowsAsync<HttpRequestException>(() => service.AskAsync(new("Question"), CancellationToken.None));
    }

    [Theory]
    [InlineData(200, "{")]
    [InlineData(200, """{"answer":""}""")]
    [InlineData(302, """{"answer":"Do not follow this redirect"}""")]
    public async Task Assistant_InvalidUpstreamResponsesFailExplicitly(int status, string body)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
        using var client = new HttpClient(handler.Object, disposeHandler: false);
        var service = new WorkspaceAssistantService(client, NullLogger<WorkspaceAssistantService>.Instance);
        await Assert.ThrowsAsync<HttpRequestException>(() => service.AskAsync(new("Question"), CancellationToken.None));
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Assistant_CancelStopsReadingTheUpstreamBodyAndTransportTimeoutsRemainDistinct()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new WaitingAssistantResponseStream()) });
        using var client = new HttpClient(handler.Object, disposeHandler: false);
        var service = new WorkspaceAssistantService(client, NullLogger<WorkspaceAssistantService>.Instance);
        using var cancellation = new CancellationTokenSource();
        var pending = service.AskAsync(new("Question"), cancellation.Token);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("Transport timeout."));
        await Assert.ThrowsAsync<TimeoutException>(() => service.AskAsync(new("Question"), CancellationToken.None));
    }

    private sealed class AssistantResponseStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task Assistant_OversizedHttpBodiesReturn413ProblemsInsteadOfServerErrors()
    {
        var handler = new LPS.UI.Core.Web.Middleware.WorkspaceExceptionHandler();
        using var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = body;
        Assert.True(await handler.TryHandleAsync(context, new BadHttpRequestException("Request body too large.", 413), CancellationToken.None));
        Assert.Equal(413, context.Response.StatusCode);
        Assert.StartsWith("application/problem+json", context.Response.ContentType);
        body.Position = 0;
        using var problem = await JsonDocument.ParseAsync(body);
        Assert.Equal("The request body is too large.", problem.RootElement.GetProperty("title").GetString());
    }

    private sealed class WaitingAssistantResponseStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    [Fact]
    public async Task JsonFiles_CancelledWriteKeepsTheOriginalAndRemovesTemporaryFiles()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "saved.json");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await WorkspaceJsonFile.WriteAsync(path, new { Name = "original" }, options, CancellationToken.None);
        var original = await File.ReadAllTextAsync(path);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WorkspaceJsonFile.WriteAsync(path, new { Name = "replacement" }, options, cancellation.Token));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task JsonFiles_SerializationFailureKeepsTheOriginalAndRemovesTemporaryFiles()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "saved.json");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await WorkspaceJsonFile.WriteAsync(path, new { Name = "original" }, options, CancellationToken.None);
        var original = await File.ReadAllTextAsync(path);
        var cycle = new List<object>();
        cycle.Add(cycle);
        await Assert.ThrowsAsync<JsonException>(() => WorkspaceJsonFile.WriteAsync(path, cycle, options, CancellationToken.None));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(_directory));
    }

    private static WorkspaceRequestService CreateRequestService(HttpMessageHandler handler,
        Microsoft.Extensions.Logging.ILogger<WorkspaceRequestService>? diagnostics = null,
        Action<HttpClient>? configureClient = null)
    {
        var settings = new Mock<IWorkspaceSettingsService>();
        settings.Setup(service => service.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceSettingsResponse("settings.json", new WorkspaceSettings(), false));
        return new WorkspaceRequestService(settings.Object, diagnostics ?? NullLogger<WorkspaceRequestService>.Instance, null,
            (_, _, _) =>
            {
                var client = new HttpClient(handler, disposeHandler: false);
                configureClient?.Invoke(client);
                return client;
            });
    }

    [Fact]
    public async Task PreviewCookies_StoreAndReplaceServerCookiesInOnePreviewSession()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.Run(async context =>
        {
            if (context.Request.Path == "/scope/set")
            {
                context.Response.Cookies.Append("state", "one", new CookieOptions { Path = "/scope" });
                context.Response.StatusCode = 308;
                context.Response.Headers.Location = "/scope/echo";
            }
            if (context.Request.Path == "/scope/replace")
                context.Response.Cookies.Append("state", "two", new CookieOptions { Path = "/scope" });
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync(context.Request.Cookies["state"] ?? "none", context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var jars = new WorkspacePreviewCookies();
        var settings = new Mock<IWorkspaceSettingsService>();
        settings.Setup(value => value.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceSettingsResponse("settings.json", new WorkspaceSettings(), false));
        var service = new WorkspaceRequestService(settings.Object, NullLogger<WorkspaceRequestService>.Instance, jars);
        var session = Guid.NewGuid();
        HttpRequestDto Page(string path) => new() { URL = url + path, HttpMethod = "GET", HttpVersion = "1.1" };
        Task<WorkspaceRequestResult> Send(string path, Guid? scope) =>
            service.SendAsync(Page(path), deadline.Token, scope);

        var set = await Send("/scope/set", session);
        Assert.Equal(308, set.StatusCode);
        Assert.Equal("none", set.Body);
        var results = await service.SendAsync(new HttpIterationDto
        {
            Name = "Cookie sequence",
            Mode = "R",
            RequestCount = "1",
            HttpRequests = [Page("/scope/replace"), Page("/scope/echo")]
        }, deadline.Token, session);
        Assert.Equal(new[] { "one", "two" }, results.Select(result => result.Body));
        Assert.Equal("two", (await Send("/scope/echo", session)).Body);
        Assert.Equal("none", (await Send("/outside", session)).Body);
        Assert.Equal("none", (await Send("/scope/echo", Guid.NewGuid())).Body);
        Assert.Equal("none", (await Send("/scope/echo", null)).Body);
    }

    [Fact]
    public async Task PlanDisabledHeaders_ReopenInWorkspaceButAreOmittedFromExecutionAndExport()
    {
        using var service = new WorkspacePlanService(Options, Metadata);
        var controller = new WorkspacePlansController(service, new HarImportService());
        var plan = CreatePlan();
        plan.Rounds[0].Iterations[0].HttpRequest.HttpHeaders["Accept"] = "text/plain";
        var scope = new WorkspaceDisabledHeaders(0, 0, null,
            new Dictionary<string, string> { ["X-Disabled"] = "not-for-export" });

        var created = await controller.Create(new() { Plan = plan, DisabledHeaders = [scope] }, CancellationToken.None);
        var id = Assert.IsType<WorkspacePlan>(Assert.IsType<CreatedAtActionResult>(created.Result).Value).Id;
        var reopened = await service.GetAsync(id, CancellationToken.None);
        Assert.Equal("not-for-export", Assert.Single(reopened.DisabledHeaders!).Headers["X-Disabled"]);
        Assert.Equal("text/plain", Assert.Single(reopened.Plan.Rounds[0].Iterations[0].HttpRequest.HttpHeaders).Value);
        foreach (var format in new[] { "json", "yaml" })
        {
            var exported = Assert.IsType<FileContentResult>(await controller.Export(id, CancellationToken.None, format));
            var text = Encoding.UTF8.GetString(exported.FileContents);
            Assert.Contains("text/plain", text);
            Assert.DoesNotContain("X-Disabled", text);
            Assert.DoesNotContain("not-for-export", text);
        }

        await controller.Update(id, new() { Plan = plan, DisabledHeaders = [scope] }, CancellationToken.None);
        Assert.Single((await service.GetAsync(id, CancellationToken.None)).DisabledHeaders!);
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(id, plan, CancellationToken.None,
            [scope with { Headers = new Dictionary<string, string> { ["accept"] = "duplicate" } }]));
    }

    private static DomainHttpRequest MapEngineRequest(HttpRequestDto request, IPlaceholderResolverService resolver, RequestSequenceUrl? sequenceUrl = null)
    {
        var mapper = new global::AutoMapper.MapperConfiguration(configuration => configuration.AddProfile(
            new global::LPS.AutoMapper.DtoToCommandProfile(resolver, "session")), NullLoggerFactory.Instance).CreateMapper();
        var command = mapper.Map<DomainHttpRequest.SetupCommand>(request, options =>
        {
            if (sequenceUrl != null) options.Items[nameof(DomainHttpRequest.SetupCommand.SequenceUrl)] = sequenceUrl;
        });
        command.SequenceUrl = sequenceUrl;
        var entity = new DomainHttpRequest(command, Mock.Of<LPS.Domain.Common.Interfaces.ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());
        Assert.True(entity.IsValid);
        return entity;
    }

    private static Task<HttpRequestMessage> BuildEngineMessage(HttpRequestDto request, IPlaceholderResolverService resolver) =>
        BuildEngineMessage(MapEngineRequest(request, resolver), resolver);

    private static async Task<HttpRequestMessage> BuildEngineMessage(DomainHttpRequest entity, IPlaceholderResolverService resolver)
    {
        var logger = Mock.Of<LPS.Domain.Common.Interfaces.ILogger>();
        var operationId = Mock.Of<IRuntimeOperationIdProvider>();
        var headers = new HttpHeadersService(HttpClientConfiguration.GetDefaultInstance(), resolver);
        var messages = new MessageService(headers, logger, operationId, Mock.Of<ICacheService<long>>(), resolver);
        return (await messages.BuildAsync(entity, "session")).HttpRequestMessage;
    }

    [Theory]
    [InlineData("${BaseUrl}", "/cart/${item}/?token=${token}&flag", "https://api.example.test/api/cart/${item}/?token=${token}&flag")]
    [InlineData("https://old.example.test", "${scheme}://${host}/cart/${item}?token=${token}", "https://api.example.test/cart/${item}?token=${token}")]
    public async Task OrderedPages_MappingResolvesKnownHostsButKeepsPathAndQueryBindingsLive(string baseUrl, string path, string expectedMappedUrl)
    {
        var values = new Dictionary<string, string>
        {
            ["${BaseUrl}"] = "https://api.example.test/api", ["${scheme}"] = "https", ["${host}"] = "api.example.test",
            ["${item}"] = "before", ["${token}"] = "before"
        };
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string input, string sessionId, CancellationToken token) =>
                values.Aggregate(input, (current, pair) => current?.Replace(pair.Key, pair.Value)!));
        var entity = MapEngineRequest(new HttpRequestDto { URL = path, HttpMethod = "GET" }, resolver.Object, new RequestSequenceUrl(baseUrl, path));
        Assert.Equal("api.example.test", entity.Url.HostName);
        Assert.Equal(expectedMappedUrl, entity.Url.Url);
        values["${item}"] = "after";
        values["${token}"] = "after";
        using var message = await BuildEngineMessage(entity, resolver.Object);
        Assert.Equal(expectedMappedUrl.Replace("${item}", "after").Replace("${token}", "after"), message.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task OrderedPages_MappingPreservesAnUnavailableCapturedUrlUntilSend()
    {
        string? capturedUrl = null;
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string input, string sessionId, CancellationToken token) =>
                capturedUrl == null ? input : input?.Replace("${NextUrl}", capturedUrl)!);
        var entity = MapEngineRequest(new HttpRequestDto { URL = "${NextUrl}", HttpMethod = "GET" }, resolver.Object,
            new RequestSequenceUrl("https://original.example.test", "${NextUrl}"));
        capturedUrl = "https://captured.example.test/cart";
        using var message = await BuildEngineMessage(entity, resolver.Object);
        Assert.Equal(capturedUrl, message.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://example.test/home-lifestyle/")]
    [InlineData("https://example.test/items//details/?flag&empty=")]
    public async Task Request_PreservesConfiguredPathAndQuery(string url)
    {
        var request = new HttpRequestDto { URL = url, HttpMethod = "GET", HttpVersion = "1.1" };
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage message, CancellationToken token) =>
            {
                Assert.Equal(url, message.RequestUri!.AbsoluteUri);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        Assert.Equal(200, (await CreateRequestService(handler.Object).SendAsync(request, CancellationToken.None)).StatusCode);

        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string value, string session, CancellationToken token) => value);
        using var engineMessage = await BuildEngineMessage(request, resolver.Object);
        Assert.Equal(url, engineMessage.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task PayloadFiles_ImportPreservesBytesAndCancelledImportsLeaveNoTemporaryFile()
    {
        var service = new WorkspacePayloadFileService(Options);
        byte[] bytes = [0, 255, 128, 13, 10];
        using var stream = new MemoryStream(bytes);
        var first = await service.ImportAsync(stream, "..\\..\\payload.bin", CancellationToken.None);
        Assert.Equal("payload.bin", first.FileName);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(first.Path));
        Assert.Equal(bytes.Length, first.Size);
        Assert.Equal(Path.Combine(_directory, "payloads"), Path.GetDirectoryName(first.Path));
        stream.Position = 0;
        var second = await service.ImportAsync(stream, "payload.bin", CancellationToken.None);
        Assert.NotEqual(first.Path, second.Path);
        stream.Position = 0;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ImportAsync(stream, "cancel.bin", cancellation.Token));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_directory, "payloads")).Length);
    }

    [Fact]
    public async Task PayloadFiles_StreamingLimitAcceptsExactly100MiBAndRejectsOneMoreByte()
    {
        var service = new WorkspacePayloadFileService(Options);
        using var stream = new MemoryStream(new byte[checked((int)WorkspacePayloadFileLimits.MaximumBytes + 1)]);
        stream.SetLength(WorkspacePayloadFileLimits.MaximumBytes);
        var accepted = await service.ImportAsync(stream, "large.bin", CancellationToken.None);
        Assert.Equal(WorkspacePayloadFileLimits.MaximumBytes, new FileInfo(accepted.Path).Length);
        stream.SetLength(WorkspacePayloadFileLimits.MaximumBytes + 1);
        stream.Position = 0;
        var error = await Assert.ThrowsAsync<ArgumentException>(() => service.ImportAsync(stream, "too-large.bin", CancellationToken.None));
        Assert.Contains("100 MiB", error.Message);
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "payloads")));
    }

    [Fact]
    public async Task PayloadFiles_ControllerRejectsOversizedUploadsBeforeReading()
    {
        var files = new Mock<IWorkspacePayloadFileService>(MockBehavior.Strict);
        var file = new Mock<IFormFile>();
        file.SetupGet(value => value.Length).Returns(WorkspacePayloadFileLimits.MaximumBytes + 1);
        var controller = new WorkspacePayloadFilesController(files.Object);
        var response = await controller.Import(new() { File = file.Object }, CancellationToken.None);
        Assert.Equal(413, Assert.IsType<ObjectResult>(response.Result).StatusCode);
        file.Verify(value => value.OpenReadStream(), Times.Never());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Request_FilePayloadsMatchEngineAndRemainReusable(bool multipart, bool inferType)
    {
        Directory.CreateDirectory(_directory);
        var binaryPath = Path.Combine(_directory, "payload.bin");
        var textPath = Path.Combine(_directory, "text.txt");
        byte[] bytes = [0, 255, 128, 13, 10];
        await File.WriteAllBytesAsync(binaryPath, bytes);
        await File.WriteAllTextAsync(textPath, "caf\u00e9");
        var payload = multipart ? new PayloadDto
        {
            Multipart = new()
            {
                Fields = [new("message", "caf\u00e9", "text/plain")],
                Files = [new("upload", binaryPath, "application/octet-stream"), new("text", textPath, "text/plain")]
            }
        } : new PayloadDto { File = binaryPath };
        if (!inferType) payload.Type = multipart ? Payload.PayloadType.Multipart : Payload.PayloadType.Binary;
        var request = new HttpRequestDto { URL = "http://example.test/upload", HttpMethod = "POST", HttpVersion = "1.1", Payload = payload };
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string value, string session, CancellationToken token) => value);
        using var engineMessage = await BuildEngineMessage(request, resolver.Object);
        byte[]? sentBody = null;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (message, token) =>
            {
                if (multipart)
                {
                    var expected = await engineMessage.Content!.ReadAsByteArrayAsync(token);
                    sentBody = await message.Content!.ReadAsByteArrayAsync(token);
                    var expectedBoundary = engineMessage.Content.Headers.ContentType!.Parameters.Single(parameter => parameter.Name == "boundary").Value!.Trim('"');
                    var actualBoundary = message.Content.Headers.ContentType!.Parameters.Single(parameter => parameter.Name == "boundary").Value!.Trim('"');
                    Assert.Equal(Encoding.Latin1.GetString(expected).Replace(expectedBoundary, "boundary"),
                        Encoding.Latin1.GetString(sentBody).Replace(actualBoundary, "boundary"));
                }
                else
                {
                    sentBody = await message.Content!.ReadAsByteArrayAsync(token);
                    Assert.Equal(bytes, sentBody);
                    Assert.Equal(engineMessage.Content!.Headers.ToString(), message.Content.Headers.ToString());
                }
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        var service = CreateRequestService(handler.Object);
        for (var index = 0; index < 2; index++)
        {
            var result = await service.SendAsync(request, CancellationToken.None);
            var sent = Assert.IsType<WorkspaceSentRequest>(result.Request);
            Assert.Equal(sentBody, Convert.FromBase64String(sent.Body));
            Assert.Equal("base64", sent.BodyEncoding);
            Assert.Equal(sentBody!.Length, sent.TotalBodyBytes);
            Assert.False(sent.Truncated);
            Assert.Contains(multipart ? "multipart/form-data; boundary=" : "application/octet-stream", sent.Headers["Content-Type"][0]);
        }
        if (inferType) Assert.Null(payload.Type);
    }

    [Fact]
    public async Task Request_MissingPayloadFilesFailBeforeSendingAndGetDoesNotReadThem()
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));
        var service = CreateRequestService(handler.Object);
        var request = new HttpRequestDto { URL = "http://example.test", HttpMethod = "POST", HttpVersion = "1.1", Payload = new() { File = Path.Combine(_directory, "missing.bin") } };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => service.SendAsync(request, CancellationToken.None));
        Assert.Contains("does not exist", error.Message);
        request.HttpMethod = "GET";
        await service.SendAsync(request, CancellationToken.None);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    private static X509Certificate2 CreateCertificate(bool client)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(client ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") }, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return new X509Certificate2(certificate.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }

    [Fact]
    public async Task Certificate_UploadPersistsYamlCompatibleFieldsWithoutChangingTheFile()
    {
        using var certificate = CreateCertificate(client: true);
        var bytes = certificate.Export(X509ContentType.Pfx, "test-password");
        using var stream = new MemoryStream(bytes);
        var result = await new WorkspaceCertificateService(Options).ImportAsync(stream, @"C:\fakepath\client.PFX", "test-password", CancellationToken.None);
        Assert.Equal(Path.Combine(_directory, "certificates"), Path.GetDirectoryName(result.ClientCertificatePath));
        Assert.EndsWith("-client.pfx", Path.GetFileName(result.ClientCertificatePath));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(result.ClientCertificatePath));
        using var loaded = ClientCertificateLoader.Load(result.ClientCertificatePath, "test-password");
        Assert.True(loaded.HasPrivateKey);
        Assert.Equal(certificate.Thumbprint, loaded.Thumbprint);
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "certificates")));
        var plan = new PlanDto { Name = "Certificate", Rounds = new List<RoundDto> { new() {
            Name = "Main", Iterations = new() { new() { Name = "Request", HttpRequest = new() {
                URL = "https://example.test", HttpMethod = "GET", ClientCertificatePath = result.ClientCertificatePath, ClientCertificatePassword = "test-password"
            } } }
        } } };
        var saved = await new WorkspacePlanService(Options, Metadata).SaveAsync(null, plan, CancellationToken.None);
        var reopened = await new WorkspacePlanService(Options, Metadata).GetAsync(saved.Id, CancellationToken.None);
        Assert.Equal(result.ClientCertificatePath, reopened.Plan.Rounds[0].Iterations[0].HttpRequest.ClientCertificatePath);
        Assert.Equal("test-password", reopened.Plan.Rounds[0].Iterations[0].HttpRequest.ClientCertificatePassword);
    }

    [Fact]
    public async Task Certificate_InvalidPasswordsOrMissingPrivateKeysLeaveNoStoredFiles()
    {
        using var certificate = CreateCertificate(client: true);
        var service = new WorkspaceCertificateService(Options);
        using var protectedFile = new MemoryStream(certificate.Export(X509ContentType.Pfx, "test-password"));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => service.ImportAsync(protectedFile, "client.p12", "wrong", CancellationToken.None));
        Assert.Contains("password", error.Message);
        using var publicOnly = new X509Certificate2(certificate.Export(X509ContentType.Cert));
        using var publicFile = new MemoryStream(publicOnly.Export(X509ContentType.Pfx));
        error = await Assert.ThrowsAsync<ArgumentException>(() => service.ImportAsync(publicFile, "client.pfx", null, CancellationToken.None));
        Assert.Contains("private key", error.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_directory, "certificates")));
    }

    [Theory]
    [InlineData("client.txt", 10)]
    [InlineData("client.pfx", 0)]
    [InlineData("client.pfx", 1024 * 1024 + 1)]
    public async Task Certificate_RejectsInvalidFormatsAndSizes(string fileName, int length)
    {
        using var stream = new MemoryStream(new byte[length]);
        await Assert.ThrowsAsync<ArgumentException>(() => new WorkspaceCertificateService(Options).ImportAsync(stream, fileName, null, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(_directory, "certificates")));
    }

    [Fact]
    public async Task Request_CertificateHandlerPresentsTheSelectedIdentityDuringTls()
    {
        using var certificate = CreateCertificate(client: true);
        using var serverCertificate = CreateCertificate(client: false);
        using var handler = HttpClientTransportFactory.CreateHandler(HttpClientConfiguration.GetDefaultInstance(),
            null, certificate, preview: true);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        // Only this loopback test trusts its generated, self-signed server certificate.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, remote, _, _) => remote?.GetCertHashString() == serverCertificate.Thumbprint;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(cancellation.Token);
            await using var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = serverCertificate,
                ClientCertificateRequired = true,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, remote, _, _) => remote?.GetCertHashString() == certificate.Thumbprint
            }, cancellation.Token);
            Assert.Equal(certificate.Thumbprint, tls.RemoteCertificate?.GetCertHashString());
            using var reader = new StreamReader(tls, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellation.Token))) { }
            await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"), cancellation.Token);
        });
        using var client = new HttpClient(handler);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            Assert.Equal("OK", await client.GetStringAsync($"https://127.0.0.1:{port}/", cancellation.Token));
        }
        finally
        {
            await server;
        }
    }

    [Fact]
    public async Task Request_AppliesCurrentServerCertificatePolicyToEachPreviewTransport()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var serverCertificate = CreateCertificate(client: false);
        using var clientCertificate = CreateCertificate(client: true);
        Directory.CreateDirectory(_directory);
        var certificatePath = Path.Combine(_directory, "client.pfx");
        await File.WriteAllBytesAsync(certificatePath, clientCertificate.Export(X509ContentType.Pfx), deadline.Token);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint =>
            endpoint.UseHttps(serverCertificate, tls =>
            {
                tls.ClientCertificateMode = Microsoft.AspNetCore.Server.Kestrel.Https.ClientCertificateMode.AllowCertificate;
                tls.ClientCertificateValidation = (certificate, _, _) => certificate.Thumbprint == clientCertificate.Thumbprint;
            })));
        await using var app = builder.Build();
        var received = new ConcurrentQueue<string?>();
        app.Run(async context =>
        {
            received.Enqueue(context.Connection.ClientCertificate?.Thumbprint);
            await context.Response.WriteAsync("OK", context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();

        var options = ValidHttpClientOptions();
        using var jars = new WorkspacePreviewCookies();
        var session = Guid.NewGuid();
        var service = new WorkspaceRequestService(PreviewSettings(options).Object, NullLogger<WorkspaceRequestService>.Instance, jars);
        HttpRequestDto Request(string? path = null) => new()
        {
            URL = address, HttpMethod = "GET", HttpVersion = "1.1", ClientCertificatePath = path
        };
        Task<WorkspaceRequestResult> Send(string? path = null, Guid? cookieSession = null)
            => service.SendAsync(Request(path), deadline.Token, cookieSession);

        await Assert.ThrowsAsync<HttpRequestException>(() => Send());
        Assert.Empty(received);

        options.AllowInvalidServerCertificates = true;
        Assert.Equal(200, (await Send()).StatusCode);
        Assert.Equal(200, (await Send(cookieSession: session)).StatusCode);
        Assert.Equal(200, (await Send(certificatePath, session)).StatusCode);
        Assert.Equal(new[] { null, null, clientCertificate.Thumbprint }, received.ToArray());

        options.ClientTimeoutInSeconds = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => Send(cookieSession: session));
        options.ClientTimeoutInSeconds = 5;
        options.AllowInvalidServerCertificates = false;
        await Assert.ThrowsAsync<HttpRequestException>(() => Send(certificatePath, session));
        Assert.Equal(3, received.Count);
    }

    [Fact]
    public async Task Request_CertificateErrorsAreActionableAndHttpIsRejectedWithoutSending()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var service = CreateRequestService(handler.Object);
        var request = new HttpRequestDto { URL = "http://example.test", HttpMethod = "GET", ClientCertificatePath = Path.Combine(_directory, "missing.pfx") };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => service.SendAsync(request, CancellationToken.None));
        Assert.Contains("HTTPS", error.Message);
        request.URL = "https://example.test";
        error = await Assert.ThrowsAsync<ArgumentException>(() => service.SendAsync(request, CancellationToken.None));
        Assert.Contains("certificate", error.Message);
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("GET", "1.1", false, false)]
    [InlineData("GET", "1.1", false, true)]
    [InlineData("HEAD", "1.1", false, true)]
    [InlineData("DELETE", "1.1", false, true)]
    [InlineData("OPTIONS", "1.1", false, true)]
    [InlineData("POST", "1.1", false, false)]
    [InlineData("POST", "1.1", false, true)]
    [InlineData("PUT", "1.1", false, true)]
    [InlineData("PATCH", "1.1", false, true)]
    [InlineData("POST", "2.0", false, true)]
    [InlineData("POST", "2.0", true, true)]
    [InlineData("GET", "2.0", true, true)]
    public async Task Request_ConstructionMatchesEngine(string method, string version, bool supportH2C, bool contentHeader)
    {
        const string raw = "{\"message\":\"caf\u00e9\"}";
        var baseUrl = supportH2C ? "http://example.test" : "https://example.test";
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string input, string sessionId, CancellationToken token) => input?.Replace("$path", "resource").Replace("$body", raw).Replace("$header", "draft")!);
        resolver.Setup(service => service.ResolvePlaceholdersAsync<bool>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string input, string sessionId, CancellationToken token) => bool.TryParse(input, out var value) && value);
        var request = new HttpRequestDto
        {
            URL = $"{baseUrl}/$path", HttpMethod = method, HttpVersion = version, SupportH2C = supportH2C.ToString(),
            Payload = new() { Type = Payload.PayloadType.Raw, Raw = "$body" },
            HttpHeaders = new() { ["X-Draft"] = "$header", ["Referrer"] = "https://example.test/source" }
        };
        if (contentHeader) request.HttpHeaders["Content-Type"] = "application/json";
        using var engineMessage = await BuildEngineMessage(request, resolver.Object);
        request.URL = $"{baseUrl}/resource";
        request.Payload.Raw = raw;
        request.HttpHeaders["X-Draft"] = "draft";
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (message, token) =>
            {
                Assert.Equal(engineMessage.RequestUri, message.RequestUri);
                Assert.Equal(engineMessage.Method, message.Method);
                Assert.Equal(engineMessage.Version, message.Version);
                Assert.Equal(engineMessage.VersionPolicy, message.VersionPolicy);
                var engineBody = engineMessage.Content == null ? null : await engineMessage.Content.ReadAsByteArrayAsync(token);
                var previewBody = message.Content == null ? null : await message.Content.ReadAsByteArrayAsync(token);
                Assert.Equal(engineBody, previewBody);
                Assert.Equal(engineMessage.Headers.ToString(), message.Headers.ToString());
                Assert.Equal(engineMessage.Content?.Headers.ToString(), message.Content?.Headers.ToString());
                Assert.Equal(new Uri("https://example.test/source"), message.Headers.Referrer);
                if (method is "POST" or "PUT" or "PATCH") Assert.Equal(Encoding.UTF8.GetBytes(raw), previewBody);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        await CreateRequestService(handler.Object).SendAsync(request, CancellationToken.None);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Request_UsesCurrentHeaderSettingsBeforeSending()
    {
        var current = new WorkspaceSettings { HttpClient = ValidHttpClientOptions() };
        current.HttpClient.HeaderValidationMode = HeaderValidationMode.Strict;
        var settings = new Mock<IWorkspaceSettingsService>();
        settings.Setup(service => service.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new WorkspaceSettingsResponse("settings.json", current, false));
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK));
        var service = new WorkspaceRequestService(settings.Object, NullLogger<WorkspaceRequestService>.Instance, null,
            (config, _, _) => new HttpClient(handler.Object, disposeHandler: false) { Timeout = config.Timeout });
        var request = new HttpRequestDto { URL = "https://example.test", HttpMethod = "GET", HttpHeaders = new() { ["X-Draft"] = "yes" } };
        await Assert.ThrowsAsync<ArgumentException>(() => service.SendAsync(request, CancellationToken.None));
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
        current.HttpClient.HeaderValidationMode = HeaderValidationMode.Lenient;
        Assert.Equal(200, (await service.SendAsync(request, CancellationToken.None)).StatusCode);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
        settings.Verify(value => value.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private static HttpClientOptions ValidHttpClientOptions() => new()
    {
        ClientTimeoutInSeconds = 5,
        PooledConnectionLifeTimeInSeconds = 60,
        PooledConnectionIdleTimeoutInSeconds = 30,
        MaxConnectionsPerServer = 10,
        HeaderValidationMode = HeaderValidationMode.Lenient,
        AllowHostOverride = false
    };

    private static Mock<IWorkspaceSettingsService> PreviewSettings(HttpClientOptions options)
    {
        var settings = new Mock<IWorkspaceSettingsService>();
        settings.Setup(value => value.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceSettingsResponse("settings.json", new WorkspaceSettings { HttpClient = options }, false));
        return settings;
    }

    [Fact]
    public async Task Request_UsesTheConfiguredTimeoutWithoutChangingCallerCancellation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var options = ValidHttpClientOptions();
        options.ClientTimeoutInSeconds = 1;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.Run(async context =>
        {
            await context.Response.StartAsync(context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        await app.StartAsync(deadline.Token);
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        var service = new WorkspaceRequestService(PreviewSettings(options).Object, NullLogger<WorkspaceRequestService>.Instance);
        var request = new HttpRequestDto { URL = address, HttpMethod = "GET", HttpVersion = "1.1" };

        await Assert.ThrowsAsync<TimeoutException>(() => service.SendAsync(request, deadline.Token));
        Assert.False(deadline.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_AppliesGlobalBodyLoggingWithoutShrinkingTheRequestPreview(bool logRequestBody)
    {
        const int logLimit = 16 * 1024;
        var raw = new string('x', logLimit) + "request-preview-only";
        var options = ValidHttpClientOptions();
        options.LogRequestBody = logRequestBody;
        var diagnostics = new Mock<ILogger<WorkspaceRequestService>>();
        diagnostics.Setup(value => value.IsEnabled(LogLevel.Debug)).Returns(true);
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (message, token) =>
            {
                await message.Content!.CopyToAsync(Stream.Null, token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        var service = new WorkspaceRequestService(PreviewSettings(options).Object, diagnostics.Object, null,
            (config, _, _) => new HttpClient(handler.Object, disposeHandler: false) { Timeout = config.Timeout });
        var result = await service.SendAsync(new HttpRequestDto
        {
            URL = "http://example.test/", HttpMethod = "POST", HttpVersion = "1.1",
            Payload = new() { Type = Payload.PayloadType.Raw, Raw = raw }
        }, CancellationToken.None);

        Assert.Equal(raw, result.Request!.Body);
        var log = Assert.Single(diagnostics.Invocations, call => call.Method.Name == nameof(Microsoft.Extensions.Logging.ILogger.Log)
            && call.Arguments[2].ToString()!.Contains("Resolved request details", StringComparison.Ordinal));
        var message = log.Arguments[2].ToString()!;
        Assert.DoesNotContain("request-preview-only", message);
        if (logRequestBody)
            Assert.Contains($"{logLimit} bytes captured (truncated)", message);
        else
            Assert.Contains("Request Body: (not logged", message);
    }

    [Theory]
    [InlineData(HeaderValidationMode.Strict, false, "Accept", "application/json", true)]
    [InlineData(HeaderValidationMode.Strict, false, "Referrer", "https://example.test/source", true)]
    [InlineData(HeaderValidationMode.Strict, false, "Content-Type", "application/json", true)]
    [InlineData(HeaderValidationMode.Strict, false, "X-Draft", "yes", false)]
    [InlineData(HeaderValidationMode.Strict, false, "Connection", "close", false)]
    [InlineData(HeaderValidationMode.Lenient, false, "X-Draft", "yes", true)]
    [InlineData(HeaderValidationMode.Lenient, false, "Idempotency-Key", "order-123", true)]
    [InlineData(HeaderValidationMode.Lenient, false, "Priority", "u=1", true)]
    [InlineData(HeaderValidationMode.Lenient, false, "Sec-CH-UA-Platform", "\"Windows\"", true)]
    [InlineData(HeaderValidationMode.Lenient, false, "Request-Id", "request-123", true)]
    [InlineData(HeaderValidationMode.Strict, false, "Priority", "u=1", false)]
    [InlineData(HeaderValidationMode.Lenient, false, "Priority", "u=1\r\nInjected: value", false)]
    [InlineData(HeaderValidationMode.Strict, false, "Idempotency-Key", "order-123", false)]
    [InlineData(HeaderValidationMode.Lenient, false, "Idempotency-Key", "order\r\nInjected: value", false)]
    [InlineData(HeaderValidationMode.Lenient, false, "Host", "example.test", false)]
    [InlineData(HeaderValidationMode.Lenient, true, "Host", "example.test", true)]
    [InlineData(HeaderValidationMode.RawPassthrough, false, "X-Draft", "yes\r\nInjected: value", false)]
    [InlineData(HeaderValidationMode.RawPassthrough, false, "X-Draft", "", false)]
    public async Task Request_HeaderPolicyMatchesEngine(HeaderValidationMode mode, bool allowHostOverride, string name, string value, bool accepted)
    {
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string input, string sessionId, CancellationToken token) => input);
        var configuration = new HttpClientConfiguration(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 1, TimeSpan.FromSeconds(30), mode, allowHostOverride);
        var headers = new HttpHeadersService(configuration, resolver.Object);
        using var engineMessage = new HttpRequestMessage(HttpMethod.Post, "https://example.test");
        using var previewMessage = new HttpRequestMessage(HttpMethod.Post, "https://example.test");
        var engineFailure = await Record.ExceptionAsync(() => headers.ApplyHeadersAsync(engineMessage, "session", new() { [name] = value }, CancellationToken.None));
        var previewFailure = Record.Exception(() => HttpHeadersService.ApplyHeader(previewMessage, name, value, mode, allowHostOverride));
        Assert.Equal(accepted, engineFailure == null);
        Assert.Equal(engineFailure?.GetType(), previewFailure?.GetType());
        Assert.Equal(engineMessage.ToString(), previewMessage.ToString());
    }

    [Theory]
    [InlineData("GET", "application/json", true)]
    [InlineData("HEAD", "application/json", true)]
    [InlineData("GET", "not a media type", false)]
    public void Request_LenientValidatesContentHeadersForBodylessMethods(string method, string value, bool accepted)
    {
        using var message = new HttpRequestMessage(new HttpMethod(method), "https://example.test");
        var failure = Record.Exception(() =>
            HttpHeadersService.ApplyHeader(message, "Content-Type", value, HeaderValidationMode.Lenient, false));
        Assert.Equal(accepted, failure == null);
        if (accepted)
            Assert.Equal("application/json", message.Content!.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Request_RejectsHeaderInjectionAfterPlaceholderResolution()
    {
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(
            "${Priority}", "session", It.IsAny<CancellationToken>()))
            .ReturnsAsync("u=1\r\nInjected: value");
        var configuration = new HttpClientConfiguration(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1),
            1, TimeSpan.FromSeconds(30), HeaderValidationMode.Lenient, false);
        var headers = new HttpHeadersService(configuration, resolver.Object);
        using var message = new HttpRequestMessage(HttpMethod.Get, "https://example.test");

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            headers.ApplyHeadersAsync(message, "session", new() { ["Priority"] = "${Priority}" }, CancellationToken.None));
        Assert.Empty(message.Headers);
    }

    [Theory]
    [InlineData("GET", false)]
    [InlineData("HEAD", false)]
    [InlineData("DELETE", false)]
    [InlineData("OPTIONS", false)]
    [InlineData("POST", true)]
    [InlineData("PUT", true)]
    [InlineData("PATCH", true)]
    public async Task Request_SendsOnceWithDraftFieldsAndReturnsHttpErrors(string method, bool sendsBody)
    {
        var request = new HttpRequestDto
        {
            URL = "https://example.test/check?draft=1", HttpMethod = method, HttpVersion = "2.0",
            HttpHeaders = new() { ["Accept"] = "application/json", ["X-Draft"] = "yes", ["Content-Type"] = "application/json" },
            Payload = new() { Type = Payload.PayloadType.Raw, Raw = "{\"message\":\"draft\"}" }
        };
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (message, token) =>
            {
                Assert.Equal(method, message.Method.Method);
                Assert.Equal(request.URL, message.RequestUri!.AbsoluteUri);
                Assert.Equal(HttpVersion.Version20, message.Version);
                Assert.Equal("yes", message.Headers.GetValues("X-Draft").Single());
                if (sendsBody)
                {
                    Assert.Equal(request.Payload.Raw, await message.Content!.ReadAsStringAsync(token));
                }
                else Assert.Equal("", await message.Content!.ReadAsStringAsync(token));
                Assert.Equal("application/json", message.Content!.Headers.ContentType!.MediaType);
                var response = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent("{\"error\":\"draft response\"}", Encoding.UTF8, "application/json")
                };
                response.Headers.Add("X-Reply", "received");
                return response;
            });
        var result = await CreateRequestService(handler.Object).SendAsync(request, CancellationToken.None);
        Assert.Equal(422, result.StatusCode);
        Assert.Equal("{\"error\":\"draft response\"}", result.Body);
        Assert.Equal(new[] { "received" }, result.Headers["X-Reply"]);
        Assert.Contains("application/json", result.Headers["Content-Type"][0]);
        Assert.Equal("text", result.BodyEncoding);
        Assert.Equal(Encoding.UTF8.GetBytes(result.Body), Convert.FromBase64String(result.BodyBase64!));
        Assert.False(result.Truncated);
        Assert.True(result.ElapsedMilliseconds >= 0);
        Assert.Equal("{\"message\":\"draft\"}", request.Payload.Raw);
        Assert.False(Directory.Exists(_directory));
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("file:///example.txt", "GET", "1.1")]
    [InlineData("/relative", "GET", "1.1")]
    [InlineData("https://example.test", "TRACE", "1.1")]
    [InlineData("https://example.test", "GET", "3.0")]
    public async Task Request_RejectsInvalidInputsWithoutSending(string url, string method, string version)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        await Assert.ThrowsAsync<ArgumentException>(() => CreateRequestService(handler.Object).SendAsync(
            new HttpRequestDto { URL = url, HttpMethod = method, HttpVersion = version }, CancellationToken.None));
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Request_LimitsResponseAndEncodesBinaryContent()
    {
        var bytes = new byte[1024 * 1024 + 20];
        bytes[0] = 255;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new("application/octet-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
        var result = await CreateRequestService(handler.Object).SendAsync(new HttpRequestDto { URL = "https://example.test", HttpMethod = "GET" }, CancellationToken.None);
        Assert.True(result.Truncated);
        Assert.Equal(1024 * 1024, result.BodyBytes);
        Assert.Equal("base64", result.BodyEncoding);
        Assert.Null(result.BodyBase64);
        Assert.Equal(bytes.Take(1024 * 1024), Convert.FromBase64String(result.Body));
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("iso-8859-1")]
    public async Task Request_TextPreviewAlsoReturnsOriginalBytesAsBase64(string charset)
    {
        const string text = "caf\u00e9";
        var bytes = Encoding.GetEncoding(charset).GetBytes(text);
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new("text/plain") { CharSet = charset };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
        var result = await CreateRequestService(handler.Object).SendAsync(
            new HttpRequestDto { URL = "https://example.test", HttpMethod = "GET" }, CancellationToken.None);
        Assert.Equal("text", result.BodyEncoding);
        Assert.Equal(text, result.Body);
        Assert.Equal(bytes, Convert.FromBase64String(result.BodyBase64!));
    }

    [Fact]
    public async Task Request_TimeoutIncludesReadingTheResponseBody()
    {
        var stream = new Mock<Stream>();
        stream.SetupGet(value => value.CanRead).Returns(true);
        stream.Setup(value => value.ReadAsync(It.IsAny<Memory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns<Memory<byte>, CancellationToken>(async (buffer, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return 0;
            });
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream.Object) });
        var service = CreateRequestService(handler.Object, configureClient: client => client.Timeout = TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<TimeoutException>(() => service.SendAsync(
            new HttpRequestDto { URL = "https://example.test", HttpMethod = "GET" }, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_PropagatesCallerCancellation(bool sequence)
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (message, token) =>
            {
                cancellation.Cancel();
                await Task.Delay(Timeout.Infinite, token);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        var service = CreateRequestService(handler.Object);
        var request = new HttpRequestDto { URL = "https://example.test", HttpMethod = "GET" };
        Task send = sequence ? service.SendAsync(new HttpIterationDto
        {
            Name = "Cancel sequence", HttpRequest = null,
            HttpRequests = [request, new() { URL = "https://example.test/not-sent", HttpMethod = "GET" }]
        }, cancellation.Token) : service.SendAsync(request, cancellation.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    private async Task<WorkspaceSettingsService> CreateSettingsServiceAsync()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "lpsSettings.json");
        await File.WriteAllTextAsync(path, """
            { "OtherRoot": { "Keep": true }, "LPSAppSettings": {
              "FileLogger": { "LogFilePath": "logs/lpslog.log", "ConsoleLogingLevel": 1, "EnableConsoleLogging": true, "DisableConsoleErrorLogging": true, "DisableFileLogging": false, "LoggingLevel": 0 },
              "Watchdog": { "MaxMemoryMB": 5000, "CoolDownMemoryMB": 4000, "MaxCPUPercentage": 80, "CoolDownCPUPercentage": 60, "CoolDownRetryTimeInMs": 100, "MaxConcurrentConnectionsCountPerHostName": 3000, "CoolDownConcurrentConnectionsCountPerHostName": 1500, "MaxCoolingPeriod": 30, "ResumeCoolingAfter": 90, "SuspensionMode": 0, "FutureOption": 42 },
              "HttpClient": { "ClientTimeoutInSeconds": 60, "PooledConnectionLifeTimeInSeconds": 1500, "PooledConnectionIdleTimeoutInSeconds": 350, "MaxConnectionsPerServer": 3000, "EnableMultipleHttp2Connections": false, "AllowAutoRedirect": false, "UseCookies": false, "HeaderValidationMode": "RawPassthrough", "AllowHostOverride": false, "AllowInvalidServerCertificates": true },
              "Dashboard": { "BuiltInDashboard": true, "Port": 8009, "RefreshRate": 3 },
              "InfluxDB": { "Enabled": false, "Url": "https://influx.example", "Token": "test-token", "Organization": "LPS", "Bucket": "LPS_Metrics" },
              "Cluster": { "GRPCPort": 5001 }
            } }
            """);
        return new WorkspaceSettingsService(path);
    }

    [Fact]
    public async Task Settings_SavePreservesUnknownFieldsAndTokenAndFeedsFutureRuns()
    {
        var service = await CreateSettingsServiceAsync();
        var loaded = await service.GetAsync(CancellationToken.None);
        Assert.True(loaded.HasInfluxDBToken);
        Assert.Null(loaded.Settings.InfluxDB.Token);
        Assert.Equal(250, loaded.Settings.LiveMetrics.PublishIntervalMs);
        loaded.Settings.Watchdog.MaxMemoryMB = 6000;
        loaded.Settings.InfluxDB.Enabled = true;
        loaded.Settings.HttpClient.EnableAutomaticDecompression = true;

        var saved = await service.SaveAsync(loaded.Settings, CancellationToken.None);

        Assert.Null(saved.Settings.InfluxDB.Token);
        Assert.True(saved.HasInfluxDBToken);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(loaded.FilePath));
        var app = document.RootElement.GetProperty("LPSAppSettings");
        Assert.True(document.RootElement.GetProperty("OtherRoot").GetProperty("Keep").GetBoolean());
        Assert.Equal(42, app.GetProperty("Watchdog").GetProperty("FutureOption").GetInt32());
        Assert.Equal(5001, app.GetProperty("Cluster").GetProperty("GRPCPort").GetInt32());
        Assert.Equal("test-token", app.GetProperty("InfluxDB").GetProperty("Token").GetString());
        Assert.True(app.GetProperty("FileLogger").TryGetProperty("ConsoleLogingLevel", out _));
        Assert.Equal(6000, (await new WorkspaceSettingsService(loaded.FilePath).GetAsync(CancellationToken.None)).Settings.Watchdog.MaxMemoryMB);
        var copied = await WorkspaceRunService.WriteSettingsAsync(_directory, 9010, 9011, CancellationToken.None, loaded.FilePath);
        using var run = JsonDocument.Parse(await File.ReadAllTextAsync(copied));
        Assert.Equal(6000, run.RootElement.GetProperty("LPSAppSettings").GetProperty("Watchdog").GetProperty("MaxMemoryMB").GetInt32());
        Assert.True(run.RootElement.GetProperty("LPSAppSettings").GetProperty("InfluxDB").GetProperty("Enabled").GetBoolean());
        var httpClient = run.RootElement.GetProperty("LPSAppSettings").GetProperty("HttpClient");
        Assert.True(httpClient.GetProperty("AllowInvalidServerCertificates").GetBoolean());
        Assert.False(httpClient.GetProperty("EnableMultipleHttp2Connections").GetBoolean());
        Assert.False(httpClient.GetProperty("AllowAutoRedirect").GetBoolean());
        Assert.False(httpClient.GetProperty("UseCookies").GetBoolean());
        Assert.True(httpClient.GetProperty("EnableAutomaticDecompression").GetBoolean());
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData("Watchdog.MaxMemoryMB")]
    [InlineData("HttpClient")]
    [InlineData("Dashboard.Port")]
    [InlineData("LiveMetrics.PublishIntervalMs")]
    [InlineData("InfluxDB.Token")]
    [InlineData("FileLogger")]
    public async Task Settings_RejectInvalidValuesWithoutWriting(string field)
    {
        var service = await CreateSettingsServiceAsync();
        var loaded = await service.GetAsync(CancellationToken.None);
        var original = await File.ReadAllTextAsync(loaded.FilePath);
        var settings = loaded.Settings;
        switch (field)
        {
            case "Watchdog.MaxMemoryMB": settings.Watchdog.MaxMemoryMB = 2000; break;
            case "HttpClient": settings.HttpClient.PooledConnectionIdleTimeoutInSeconds = 1600; break;
            case "Dashboard.Port": settings.Dashboard.Port = 70000; break;
            case "LiveMetrics.PublishIntervalMs": settings.LiveMetrics.PublishIntervalMs = 0; break;
            case "InfluxDB.Token": settings.InfluxDB.Enabled = true; settings.InfluxDB.Token = ""; break;
            case "FileLogger": settings = settings with { FileLogger = null! }; break;
        }

        var failure = await Assert.ThrowsAsync<ValidationException>(() => service.SaveAsync(settings, CancellationToken.None));

        Assert.Contains(failure.Errors, error => error.PropertyName == field);
        Assert.Equal(original, await File.ReadAllTextAsync(loaded.FilePath));
    }

    [Fact]
    public async Task Settings_TokenCanBeReplacedOrExplicitlyCleared()
    {
        var service = await CreateSettingsServiceAsync();
        var loaded = await service.GetAsync(CancellationToken.None);
        loaded.Settings.InfluxDB.Token = "replacement-test-token";
        var replaced = await service.SaveAsync(loaded.Settings, CancellationToken.None);
        Assert.True(replaced.HasInfluxDBToken);
        Assert.Null(replaced.Settings.InfluxDB.Token);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(loaded.FilePath));
        Assert.Equal("replacement-test-token", document.RootElement.GetProperty("LPSAppSettings").GetProperty("InfluxDB").GetProperty("Token").GetString());

        replaced.Settings.InfluxDB.Token = "";
        var cleared = await service.SaveAsync(replaced.Settings, CancellationToken.None);
        Assert.False(cleared.HasInfluxDBToken);
        Assert.False((await service.GetAsync(CancellationToken.None)).HasInfluxDBToken);
    }

    [Fact]
    public async Task Runs_CopyConfiguredSettingsWithoutChangingTheSource()
    {
        Directory.CreateDirectory(_directory);
        var source = Path.Combine(_directory, "lpsSettings.json");
        var original = """
            { "LPSAppSettings": {
              "Watchdog": { "MaxMemoryMB": 5000 },
              "Dashboard": { "BuiltInDashboard": true, "Port": 8009, "RefreshRate": 7 },
              "LiveMetrics": { "PublishIntervalMs": 250 },
              "InfluxDB": { "Enabled": true, "Url": "https://influx.example", "Token": "test-token" }
            } }
            """;
        await File.WriteAllTextAsync(source, original);
        var runDirectory = Path.Combine(_directory, "run");
        Directory.CreateDirectory(runDirectory);

        var copied = await WorkspaceRunService.WriteSettingsAsync(runDirectory, 9010, 9011, CancellationToken.None, source);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(copied));
        var settings = document.RootElement.GetProperty("LPSAppSettings");
        Assert.Equal(7, settings.GetProperty("Dashboard").GetProperty("RefreshRate").GetInt32());
        Assert.Equal(9010, settings.GetProperty("Dashboard").GetProperty("Port").GetInt32());
        Assert.False(settings.GetProperty("Dashboard").GetProperty("BuiltInDashboard").GetBoolean());
        Assert.Equal(9011, settings.GetProperty("Cluster").GetProperty("MasterNodePort").GetInt32());
        Assert.False(settings.GetProperty("Cluster").TryGetProperty("GRPCPort", out _));
        Assert.True(settings.GetProperty("InfluxDB").GetProperty("Enabled").GetBoolean());
        Assert.Equal("test-token", settings.GetProperty("InfluxDB").GetProperty("Token").GetString());
        Assert.Equal(5000, settings.GetProperty("Watchdog").GetProperty("MaxMemoryMB").GetInt32());
        Assert.Equal(250, settings.GetProperty("LiveMetrics").GetProperty("PublishIntervalMs").GetInt32());
        Assert.Equal(original, await File.ReadAllTextAsync(source));
    }

    [Fact]
    public void BundledDashboard_ContainsWorkspaceEntryPointAndReferencedAssets()
    {
        var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var index = File.ReadAllText(Path.Combine(webRoot, "index.html"));
        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(webRoot, "asset-manifest.json")));
        var files = assets.RootElement.GetProperty("files");
        Assert.Equal("/index.html", files.GetProperty("index.html").GetString());
        Assert.Contains(files.GetProperty("main.js").GetString()!, index);
        Assert.Contains(files.GetProperty("main.css").GetString()!, index);
        foreach (var asset in files.EnumerateObject())
        {
            var relativePath = asset.Value.GetString()!.TrimStart('/');
            Assert.True(File.Exists(Path.Combine(webRoot, relativePath)), $"Missing bundled asset: {relativePath}");
        }
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(webRoot, "manifest.json")));
        foreach (var icon in manifest.RootElement.GetProperty("icons").EnumerateArray())
        {
            var relativePath = icon.GetProperty("src").GetString()!.TrimStart('/');
            Assert.True(File.Exists(Path.Combine(webRoot, relativePath)), $"Missing bundled icon: {relativePath}");
        }
        Assert.True(File.Exists(Path.Combine(webRoot, "lps-logo.svg")));
    }

    [Fact]
    public void BackgroundLaunch_PreservesArgumentsAndIsolatesConsoleStreams()
    {
        var args = new[] { "--port", "8017", "--open-browser", "true", "--data-directory", _directory, "--webroot", "folder with spaces" };
        var configuration = new ConfigurationBuilder().AddCommandLine(args).Build();
        var start = WebUiCommand.CreateStartInfo(args, configuration, Options, 8017);
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.True(start.RedirectStandardInput);
        Assert.True(start.RedirectStandardOutput);
        Assert.True(start.RedirectStandardError);
        Assert.Equal(Options.RunnerAssemblyPath, start.ArgumentList[0]);
        Assert.Equal("ui", start.ArgumentList[1]);
        var child = new ConfigurationBuilder().AddCommandLine(start.ArgumentList.Skip(2).ToArray()).Build();
        Assert.True(child.GetValue<bool>("background-host"));
        Assert.False(child.GetValue<bool>("open-browser"));
        Assert.Equal(8017, WebUiHost.GetPort(child));
        Assert.Equal(_directory, WebUiHost.GetOptions(child).DataDirectory);
        Assert.Equal(Path.GetFullPath("folder with spaces"), child["webroot"]);
    }

    [Theory]
    [InlineData("1023")]
    [InlineData("65536")]
    public void UiHost_RejectsInvalidPorts(string port)
    {
        var configuration = new ConfigurationBuilder().AddCommandLine(new[] { "--port", port }).Build();
        Assert.Throws<ArgumentOutOfRangeException>(() => WebUiHost.GetPort(configuration));
    }

    [Fact]
    public async Task Host_StopWaitsForResponseAndUsesTheCurrentInstanceIdentity()
    {
        var lifetime = new Mock<IHostApplicationLifetime>();
        Func<object, Task>? completed = null;
        object? completionState = null;
        var response = new Mock<IHttpResponseFeature>();
        response.Setup(value => value.OnCompleted(It.IsAny<Func<object, Task>>(), It.IsAny<object>()))
            .Callback<Func<object, Task>, object>((callback, state) => { completed = callback; completionState = state; });
        var context = new DefaultHttpContext();
        context.Features.Set(response.Object);
        var controller = new WorkspaceHostController(Options, lifetime.Object) { ControllerContext = new ControllerContext { HttpContext = context } };
        var status = Assert.IsType<WorkspaceHostStatus>(Assert.IsType<OkObjectResult>(controller.Get().Result).Value);
        Assert.Equal(WorkspaceHostStatus.ApplicationName, status.Application);
        Assert.Equal(Environment.ProcessId, status.ProcessId);
        Assert.Equal(Path.GetFullPath(_directory), status.DataDirectory);
        Assert.False(status.IsStopping);

        Assert.IsType<ConflictObjectResult>(controller.Stop(Guid.NewGuid()));
        Assert.Null(completed);
        Assert.IsType<AcceptedResult>(controller.Stop(status.InstanceId));
        lifetime.Verify(value => value.StopApplication(), Times.Never);
        await completed!(completionState!);
        lifetime.Verify(value => value.StopApplication(), Times.Once);
    }

    [Fact]
    public async Task ValidationErrors_RetainFieldPathsInProblemResponse()
    {
        var handlerType = typeof(WebUiHost).Assembly.GetType("LPS.UI.Core.Web.Middleware.WorkspaceExceptionHandler", throwOnError: true)!;
        var handler = (IExceptionHandler)Activator.CreateInstance(handlerType, nonPublic: true)!;
        using var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = body;
        const string field = "Rounds[0].Iterations[0].TerminationRules";
        var exception = new ValidationException(new[] { new ValidationFailure(field, "Invalid grace period.") });

        Assert.True(await handler.TryHandleAsync(context, exception, CancellationToken.None));

        Assert.Equal(400, context.Response.StatusCode);
        Assert.StartsWith("application/problem+json", context.Response.ContentType);
        body.Position = 0;
        using var problem = await JsonDocument.ParseAsync(body);
        Assert.Equal("Invalid grace period.", problem.RootElement.GetProperty("errors").GetProperty(field)[0].GetString());
    }

    [Theory]
    [InlineData("127.0.0.1:8010", null, "1", "/api/workspace/plans", 200)]
    [InlineData("localhost:8010", "http://127.0.0.1:8010", "1", "/api/workspace/plans", 200)]
    [InlineData("127.0.0.1:8010", null, null, "/api/workspace/plans", 403)]
    [InlineData("example.invalid", null, "1", "/api/workspace/plans", 403)]
    [InlineData("127.0.0.1:8010", "https://example.invalid", "1", "/api/workspace/plans", 403)]
    [InlineData("127.0.0.1:8010", "null", "1", "/api/workspace/plans", 403)]
    [InlineData("127.0.0.1:8010", "https://example.invalid", null, "/hubs/metrics", 403)]
    [InlineData("127.0.0.1:8010", "http://localhost:8010", null, "/hubs/metrics", 200)]
    [InlineData("127.0.0.1:8010", null, "1", "/api/workspace/host/stop", 200)]
    [InlineData("127.0.0.1:8010", null, null, "/api/workspace/host/stop", 403)]
    [InlineData("127.0.0.1:8010", "https://example.invalid", "1", "/api/workspace/host/stop", 403)]
    public async Task Access_RequiresLocalHostAndOriginAndProtectsWorkspaceApi(string host, string? origin, string? header, string path, int expectedStatus)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        context.Request.Path = path;
        if (origin != null) context.Request.Headers.Origin = origin;
        if (header != null) context.Request.Headers["X-LPS-Workspace"] = header;
        var reachedEndpoint = false;
        var middleware = new LocalWorkspaceAccessMiddleware(_ => { reachedEndpoint = true; return Task.CompletedTask; });

        await middleware.InvokeAsync(context);

        Assert.Equal(expectedStatus, context.Response.StatusCode);
        Assert.Equal(expectedStatus == 200, reachedEndpoint);
    }

    [Fact]
    public async Task Plans_PageEachScopeAndPreviewTwentyWithoutReadingDefinitions()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var collections = new WorkspaceCollectionService(Metadata);
        var collection = await collections.SaveAsync(null, "Payments", CancellationToken.None);
        var started = DateTimeOffset.UtcNow;
        var saved = new List<WorkspacePlan>();
        foreach (var unfiled in new[] { false, true })
            for (var index = 0; index < 45; index++)
            {
                var plan = CreatePlan();
                plan.Name = $"{(unfiled ? "Unfiled" : "Filed")} {index:D2}";
                var item = await service.SaveAsync(null, plan, CancellationToken.None);
                plan.Name += "%_";
                await Metadata.SavePlanAsync(item with { UpdatedAt = started }, CancellationToken.None);
                if (!unfiled) await collections.MovePlanAsync(item.Id, collection.Id, CancellationToken.None);
                saved.Add(item);
            }
        foreach (var item in saved)
            await File.WriteAllTextAsync(Path.Combine(_directory, "plans", $"{item.Id}.json"), "unreadable definition");
        foreach (var unfiled in new[] { false, true })
        {
            var first = await service.ListAsync(CancellationToken.None, collectionId: unfiled ? null : collection.Id, unfiled: unfiled);
            var second = await service.ListAsync(CancellationToken.None, cursor: first.NextCursor, collectionId: unfiled ? null : collection.Id, unfiled: unfiled);
            var third = await service.ListAsync(CancellationToken.None, cursor: second.NextCursor, collectionId: unfiled ? null : collection.Id, unfiled: unfiled);
            Assert.Equal(new[] { 20, 20, 5 }, new[] { first.Items.Count, second.Items.Count, third.Items.Count });
            Assert.Equal(45, first.TotalCount);
            Assert.Null(third.NextCursor);
            var expected = saved.Where((_, index) => (index >= 45) == unfiled).Select(item => item.Id).Order();
            Assert.Equal(expected, first.Items.Concat(second.Items).Concat(third.Items).Select(item => item.Id).Order());
            Assert.All(first.Items, item => Assert.Equal(unfiled ? null : collection.Id, item.CollectionId));
            Assert.False(JsonSerializer.SerializeToElement(first.Items[0], new JsonSerializerOptions(JsonSerializerDefaults.Web))
                .TryGetProperty("plan", out _));
            var found = await service.ListAsync(CancellationToken.None, search: "44%_", collectionId: unfiled ? null : collection.Id, unfiled: unfiled);
            Assert.Equal(1, found.TotalCount);
            Assert.Single(found.Items);
        }
        var preview = await service.PreviewAsync(new[] { collection.Id }, null, CancellationToken.None);
        Assert.Equal(90, preview.TotalCount);
        Assert.All(preview.Groups, group => { Assert.Equal(20, group.Items.Count); Assert.Equal(45, group.TotalCount); });
        Assert.Equal(20, (await service.PreviewAsync(new[] { collection.Id }, "Payments", CancellationToken.None))
            .Groups.Single(group => group.CollectionId == collection.Id).Items.Count);
        await collections.MovePlanAsync(saved[0].Id, null, CancellationToken.None);
        Assert.Equal(46, (await service.ListAsync(CancellationToken.None, unfiled: true)).TotalCount);
        await collections.DeleteAsync(collection.Id, CancellationToken.None);
        Assert.Equal(90, (await service.ListAsync(CancellationToken.None, unfiled: true)).TotalCount);
        await Assert.ThrowsAsync<ArgumentException>(() => service.ListAsync(CancellationToken.None, collectionId: collection.Id, unfiled: true));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.ListAsync(CancellationToken.None, collectionId: collection.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ListAsync(CancellationToken.None, cursor: "invalid"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plans_SavingKeepsOrderPreviewsAndExistingPageCursorsStable(bool unfiled)
    {
        using var service = new WorkspacePlanService(Options, Metadata);
        var collection = await new WorkspaceCollectionService(Metadata).SaveAsync(null, "Stable order", CancellationToken.None);
        for (var index = 0; index < 25; index++)
        {
            var plan = CreatePlan();
            plan.Name = $"Stable {index:D2}";
            var saved = await service.SaveAsync(null, plan, CancellationToken.None);
            if (!unfiled) await Metadata.SetPlanCollectionAsync(saved.Id, collection.Id, CancellationToken.None);
        }
        var collectionId = unfiled ? (Guid?)null : collection.Id;
        var first = await service.ListAsync(CancellationToken.None, collectionId: collectionId, unfiled: unfiled);
        var second = await service.ListAsync(CancellationToken.None, cursor: first.NextCursor, collectionId: collectionId, unfiled: unfiled);
        var originalOrder = first.Items.Concat(second.Items).Select(item => item.Id).ToArray();
        foreach (var item in new[] { first.Items[5], first.Items[^1], second.Items[^1] })
        {
            var saved = await service.GetAsync(item.Id, CancellationToken.None);
            saved.Plan.Name += " renamed";
            var updated = await service.SaveAsync(item.Id, saved.Plan, CancellationToken.None);
            Assert.True(updated.UpdatedAt > item.UpdatedAt);
        }

        var refreshed = await service.ListAsync(CancellationToken.None, collectionId: collectionId, unfiled: unfiled, search: "Stable");
        var continued = await service.ListAsync(CancellationToken.None, cursor: first.NextCursor, collectionId: collectionId, unfiled: unfiled);
        Assert.Equal(originalOrder, refreshed.Items.Concat(continued.Items).Select(item => item.Id));
        Assert.Equal(first.NextCursor, refreshed.NextCursor);
        Assert.EndsWith(" renamed", refreshed.Items[5].Name);
        var previews = await service.PreviewAsync([collection.Id], null, CancellationToken.None);
        Assert.Equal(first.Items.Select(item => item.Id),
            previews.Groups.Single(group => group.CollectionId == collectionId).Items.Select(item => item.Id));

        using var restartedMetadata = new WorkspaceMetadataStore(Options);
        using var restarted = new WorkspacePlanService(Options, restartedMetadata);
        var restored = await restarted.ListAsync(CancellationToken.None, limit: 50, collectionId: collectionId, unfiled: unfiled);
        Assert.Equal(originalOrder, restored.Items.Select(item => item.Id));
        var created = await restarted.SaveAsync(null, CreatePlan(), CancellationToken.None);
        if (!unfiled) await restartedMetadata.SetPlanCollectionAsync(created.Id, collection.Id, CancellationToken.None);
        var withNewPlan = await restarted.ListAsync(CancellationToken.None, limit: 50, collectionId: collectionId, unfiled: unfiled);
        Assert.Equal(new[] { created.Id }.Concat(originalOrder), withNewPlan.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task Plans_UpgradePreservesExistingOrderAndFreezesPositionsAcrossSaves()
    {
        Directory.CreateDirectory(_directory);
        var ids = Enumerable.Range(1, 3).Select(index => Guid.Parse($"00000000-0000-0000-0000-{index:D12}")).ToArray();
        var updated = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(_directory, "workspace.db")};Pooling=False"))
        {
            await connection.OpenAsync();
            using var schema = connection.CreateCommand();
            schema.CommandText = """
                CREATE TABLE metadata_migrations (name TEXT PRIMARY KEY);
                INSERT INTO metadata_migrations VALUES ('legacy-json-v1'), ('plan-metadata-v1');
                CREATE TABLE plans (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, name_key TEXT NOT NULL,
                    updated_at TEXT NOT NULL, updated_ticks INTEGER NOT NULL);
                """;
            await schema.ExecuteNonQueryAsync();
            for (var index = 0; index < ids.Length; index++)
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO plans VALUES (@id, 'Existing', 'EXISTING', @updated, @ticks)";
                insert.Parameters.AddWithValue("@id", ids[index].ToString());
                var timestamp = updated.AddDays(index == 0 ? 0 : 1);
                insert.Parameters.AddWithValue("@updated", timestamp.ToString("O"));
                insert.Parameters.AddWithValue("@ticks", timestamp.UtcTicks);
                await insert.ExecuteNonQueryAsync();
            }
        }
        var expected = ids.Reverse().ToArray();
        Assert.Equal(expected, (await Metadata.ListPlansAsync(20, null, null, null, false, CancellationToken.None)).Items.Select(item => item.Id));
        await Metadata.SavePlanAsync(new WorkspacePlan(ids[0], DateTimeOffset.UtcNow, CreatePlan()), CancellationToken.None);
        using var restarted = new WorkspaceMetadataStore(Options);
        var after = await restarted.ListPlansAsync(20, null, null, null, false, CancellationToken.None);
        Assert.Equal(expected, after.Items.Select(item => item.Id));
        Assert.Equal("Workspace test", after.Items[^1].Name);
        Assert.True(after.Items[^1].UpdatedAt > updated);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public async Task Plans_LoadMoreOnlyWhenAnotherPlanExists(int count, bool more)
    {
        var service = new WorkspacePlanService(Options, Metadata);
        for (var index = 0; index < count; index++)
            await service.SaveAsync(null, CreatePlan(), CancellationToken.None);
        var first = await service.ListAsync(CancellationToken.None, unfiled: true);
        Assert.Equal(20, first.Items.Count);
        Assert.Equal(count, first.TotalCount);
        Assert.Equal(more, first.NextCursor != null);
        if (more)
        {
            var last = await service.ListAsync(CancellationToken.None, cursor: first.NextCursor, unfiled: true);
            Assert.Single(last.Items);
            Assert.DoesNotContain(last.Items[0].Id, first.Items.Select(item => item.Id));
            Assert.Null(last.NextCursor);
        }
    }

    [Fact]
    public async Task Plans_UpgradeExistingDatabaseOnceAndKeepMetadataCurrentAfterRenameAndDelete()
    {
        Directory.CreateDirectory(_directory);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(_directory, "workspace.db")};Pooling=False"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE metadata_migrations (name TEXT PRIMARY KEY); INSERT INTO metadata_migrations VALUES ('legacy-json-v1');";
            await command.ExecuteNonQueryAsync();
        }
        var id = Guid.NewGuid();
        var path = Path.Combine(_directory, "plans", $"{id}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var legacy = new WorkspacePlan(id, DateTimeOffset.UtcNow, CreatePlan());
        var original = JsonSerializer.Serialize(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await File.WriteAllTextAsync(path, original);
        var service = new WorkspacePlanService(Options, Metadata);
        Assert.Equal(id, Assert.Single((await service.ListAsync(CancellationToken.None)).Items).Id);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        legacy.Plan.Name = "Renamed indexed plan";
        await service.SaveAsync(id, legacy.Plan, CancellationToken.None);
        Assert.Empty((await service.ListAsync(CancellationToken.None, search: "Workspace test")).Items);
        Assert.Equal(id, Assert.Single((await service.ListAsync(CancellationToken.None, search: "Renamed")).Items).Id);
        await File.WriteAllTextAsync(path, "not JSON");
        using var restarted = new WorkspaceMetadataStore(Options);
        Assert.Equal(id, Assert.Single((await new WorkspacePlanService(Options, restarted).ListAsync(CancellationToken.None)).Items).Id);
        await File.WriteAllTextAsync(path, original);
        await service.DeleteAsync(id, CancellationToken.None);
        Assert.Empty((await service.ListAsync(CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Collections_PageBeyondTwentyAndKeepUnloadedMembershipAuthoritative()
    {
        var plans = new WorkspacePlanService(Options, Metadata);
        var plan = await plans.SaveAsync(null, CreatePlan(), CancellationToken.None);
        var service = new WorkspaceCollectionService(Metadata);
        var created = new List<WorkspaceCollection>();
        for (var index = 0; index < 45; index++)
            created.Add(await service.SaveAsync(null, $"Collection {index:D2}", CancellationToken.None));
        await service.MovePlanAsync(plan.Id, created[^1].Id, CancellationToken.None);
        var first = await service.ListAsync(CancellationToken.None);
        Assert.Equal(20, first.Items.Count);
        Assert.Equal(45, first.TotalCount);
        Assert.Equal(created.Take(20).Select(item => item.Id), first.Items.Select(item => item.Id));
        Assert.Equal(created[^1].Id, Assert.Single((await plans.ListAsync(CancellationToken.None)).Items).CollectionId);
        var second = await service.ListAsync(CancellationToken.None, cursor: first.NextCursor);
        var third = await service.ListAsync(CancellationToken.None, cursor: second.NextCursor);
        Assert.Equal(20, second.Items.Count);
        Assert.Equal(5, third.Items.Count);
        Assert.Null(third.NextCursor);
        Assert.Equal(created.Select(item => item.Id), first.Items.Concat(second.Items).Concat(third.Items).Select(item => item.Id));
        var found = await service.ListAsync(CancellationToken.None, search: plan.Plan.Name);
        Assert.Equal(created[^1].Id, Assert.Single(found.Items).Id);
        Assert.Single(found.Items[0].PlanIds);
        await service.MovePlanAsync(plan.Id, null, CancellationToken.None);
        Assert.Null((await plans.GetAsync(plan.Id, CancellationToken.None)).CollectionId);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public async Task Metadata_PagingHasMoreOnlyWhenThereIsAnotherRow(int count, bool hasMore)
    {
        var plans = new WorkspacePlanService(Options, Metadata);
        var collections = new WorkspaceCollectionService(Metadata);
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < count; index++)
        {
            await collections.SaveAsync(null, $"Collection {index}", CancellationToken.None);
            await Metadata.SaveRunAsync(new(Guid.NewGuid(), Guid.NewGuid(), $"Run {index}", "Completed", now,
                now, 0, 8009, CreatePlan()), CancellationToken.None);
        }
        var collectionPage = await collections.ListAsync(CancellationToken.None);
        var runPage = await Metadata.ListRunsAsync(20, null, null, null, CancellationToken.None);
        Assert.Equal(20, collectionPage.Items.Count);
        Assert.Equal(20, runPage.Items.Count);
        Assert.Equal(hasMore, collectionPage.NextCursor != null);
        Assert.Equal(hasMore, runPage.NextCursor != null);
        if (hasMore)
        {
            var last = await Metadata.ListRunsAsync(20, runPage.NextCursor, null, null, CancellationToken.None);
            Assert.Single(last.Items);
            Assert.DoesNotContain(last.Items[0].Id, runPage.Items.Select(item => item.Id));
            Assert.Null(last.NextCursor);
        }
    }

    [Fact]
    public async Task Metadata_ImportsLegacyOnceAndListsHistoryWithoutOpeningRunArtifacts()
    {
        Directory.CreateDirectory(_directory);
        var collection = new WorkspaceCollection(Guid.NewGuid(), "Imported", new[] { Guid.NewGuid() });
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var collectionPath = Path.Combine(_directory, "collections.json");
        var original = JsonSerializer.Serialize(new[] { collection }, json);
        await File.WriteAllTextAsync(collectionPath, original);
        var started = DateTimeOffset.UtcNow;
        var ids = new List<Guid>();
        for (var index = 0; index < 45; index++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            var directory = Path.Combine(_directory, "runs", id.ToString());
            Directory.CreateDirectory(directory);
            var run = new WorkspaceRun(id, Guid.NewGuid(), index == 44 ? "Find literal %_" : $"Run {index}",
                index == 44 ? "Failed" : "Completed", started, started, index == 44 ? 1 : 0, 8009, CreatePlan());
            await File.WriteAllTextAsync(Path.Combine(directory, "run.json"), JsonSerializer.Serialize(run, json));
        }
        var plans = new WorkspacePlanService(Options, Metadata);
        var runs = new WorkspaceRunService(plans, Options, NullLogger<WorkspaceRunService>.Instance, Metadata);
        var first = await runs.ListAsync(CancellationToken.None);
        Assert.Equal(original, await File.ReadAllTextAsync(collectionPath));
        Assert.Equal(45, first.TotalCount);
        Assert.False(JsonSerializer.SerializeToElement(first.Items[0], json).TryGetProperty("plan", out _));
        var details = await runs.GetAsync(ids[0], CancellationToken.None);
        Assert.Equal("Workspace test", details.Run.Plan.Name);
        foreach (var id in ids)
        {
            await File.WriteAllTextAsync(Path.Combine(_directory, "runs", id.ToString(), "run.json"), "not JSON");
            File.Delete(Path.Combine(_directory, "runs", id.ToString(), "plan.json"));
        }
        await File.WriteAllTextAsync(collectionPath, "not JSON");
        using var restarted = new WorkspaceMetadataStore(Options);
        var restoredRuns = new WorkspaceRunService(new WorkspacePlanService(Options, restarted), Options,
            NullLogger<WorkspaceRunService>.Instance, restarted);
        var restored = await restoredRuns.ListAsync(CancellationToken.None);
        var second = await restoredRuns.ListAsync(CancellationToken.None, cursor: restored.NextCursor);
        var third = await restoredRuns.ListAsync(CancellationToken.None, cursor: second.NextCursor);
        Assert.Equal(ids.Order(), restored.Items.Concat(second.Items).Concat(third.Items).Select(item => item.Id).Order());
        Assert.Equal(5, third.Items.Count);
        Assert.Null(third.NextCursor);
        var found = await restoredRuns.ListAsync(CancellationToken.None, search: "%_", status: "Failed");
        Assert.Equal(ids[^1], Assert.Single(found.Items).Id);
        Assert.Empty((await restoredRuns.ListAsync(CancellationToken.None, search: "%_", status: "Completed")).Items);
        Assert.Equal(collection.PlanIds, (await restarted.GetCollectionAsync(collection.Id, CancellationToken.None)).PlanIds);
    }

    [Fact]
    public async Task Metadata_RejectsInvalidPageInputs()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Metadata.ListRunsAsync(51, null, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Metadata.ListRunsAsync(20, "bad cursor", null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Metadata.ListCollectionsAsync(20, "-1", null, CancellationToken.None));
    }

    [Fact]
    public async Task Collections_PersistMoveRenameAndRemoveWithoutChangingTests()
    {
        var plans = new WorkspacePlanService(Options, Metadata);
        var test = await plans.SaveAsync(null, CreatePlan(), CancellationToken.None);
        var original = await File.ReadAllTextAsync(Path.Combine(_directory, "plans", $"{test.Id}.json"));
        var service = new WorkspaceCollectionService(Metadata);
        var first = await service.SaveAsync(null, " Payments ", CancellationToken.None);
        var second = await service.SaveAsync(null, "Accounts", CancellationToken.None);
        await service.MovePlanAsync(test.Id, first.Id, CancellationToken.None);
        await service.MovePlanAsync(test.Id, second.Id, CancellationToken.None);
        Assert.Empty((await service.GetAsync(first.Id, CancellationToken.None)).PlanIds);
        Assert.Equal(new[] { test.Id }, (await service.GetAsync(second.Id, CancellationToken.None)).PlanIds);
        await service.SaveAsync(second.Id, "Renamed", CancellationToken.None);
        var restored = new WorkspaceCollectionService(Metadata);
        var collection = await restored.GetAsync(second.Id, CancellationToken.None);
        Assert.Equal("Renamed", collection.Name);
        Assert.Equal(new[] { test.Id }, collection.PlanIds);
        await service.MovePlanAsync(test.Id, null, CancellationToken.None);
        Assert.All((await service.ListAsync(CancellationToken.None)).Items, item => Assert.Empty(item.PlanIds));
        await service.MovePlanAsync(test.Id, second.Id, CancellationToken.None);
        await service.DeleteAsync(second.Id, CancellationToken.None);
        Assert.Single((await service.ListAsync(CancellationToken.None)).Items);
        Assert.Null((await plans.GetAsync(test.Id, CancellationToken.None)).CollectionId);
        Assert.Equal("Payments", (await service.GetAsync(first.Id, CancellationToken.None)).Name);
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Combine(_directory, "plans", $"{test.Id}.json")));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task Collections_RejectInvalidNamesAndMissingDestinationsWithoutLosingMembership()
    {
        var plans = new WorkspacePlanService(Options, Metadata);
        var test = await plans.SaveAsync(null, CreatePlan(), CancellationToken.None);
        var service = new WorkspaceCollectionService(Metadata);
        var collection = await service.SaveAsync(null, "Payments", CancellationToken.None);
        await service.MovePlanAsync(test.Id, collection.Id, CancellationToken.None);
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(null, "  ", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(null, new string('x', 61), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(null, " payments ", CancellationToken.None));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.MovePlanAsync(test.Id, Guid.NewGuid(), CancellationToken.None));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.MovePlanAsync(Guid.NewGuid(), collection.Id, CancellationToken.None));
        Assert.Equal(new[] { test.Id }, (await service.GetAsync(collection.Id, CancellationToken.None)).PlanIds);
        Assert.Single((await service.ListAsync(CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Collections_ConcurrentMovesRetainEveryTestAndOneMembershipPerTest()
    {
        var plans = new WorkspacePlanService(Options, Metadata);
        var tests = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => plans.SaveAsync(null, CreatePlan(), CancellationToken.None)));
        var service = new WorkspaceCollectionService(Metadata);
        var first = await service.SaveAsync(null, "First", CancellationToken.None);
        var second = await service.SaveAsync(null, "Second", CancellationToken.None);
        await Task.WhenAll(tests.SelectMany(test => new[] {
            service.MovePlanAsync(test.Id, first.Id, CancellationToken.None),
            service.MovePlanAsync(test.Id, second.Id, CancellationToken.None)
        }));
        var memberships = (await service.ListAsync(CancellationToken.None)).Items.SelectMany(item => item.PlanIds).ToArray();
        Assert.Equal(tests.Length, memberships.Length);
        Assert.Equal(tests.Select(item => item.Id).Order(), memberships.Order());
    }

    [Fact]
    public async Task Plans_RejectMissingRequestAndEmptyRound()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var invalid = CreatePlan();
        invalid.Rounds[0].Iterations[0].HttpRequest = null!;
        await Assert.ThrowsAsync<ValidationException>(() => service.SaveAsync(null, invalid, CancellationToken.None));
        invalid.Rounds[0].Iterations.Clear();
        await Assert.ThrowsAsync<ValidationException>(() => service.SaveAsync(null, invalid, CancellationToken.None));
        invalid.Rounds = null!;
        await Assert.ThrowsAsync<ValidationException>(() => service.SaveAsync(null, invalid, CancellationToken.None));
        Assert.Empty((await service.ListAsync(CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Plans_PersistAcrossServiceInstancesAndSupportUpdateAndDelete()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var created = await service.SaveAsync(null, CreatePlan(), CancellationToken.None);
        var restored = await new WorkspacePlanService(Options, Metadata).GetAsync(created.Id, CancellationToken.None);
        Assert.Equal("Workspace test", restored.Plan.Name);
        Assert.Equal("true", restored.Plan.Rounds[0].RunClientsSequentially);
        Assert.Single((await service.ListAsync(CancellationToken.None)).Items);

        restored.Plan.Name = "Updated test";
        var updated = await service.SaveAsync(created.Id, restored.Plan, CancellationToken.None);
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal("Updated test", (await service.GetAsync(created.Id, CancellationToken.None)).Plan.Name);

        await service.DeleteAsync(created.Id, CancellationToken.None);
        Assert.Empty((await service.ListAsync(CancellationToken.None)).Items);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.GetAsync(created.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Plans_PersistRampDurationAndRejectConflictingArrivalDelay()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var plan = CreatePlan();
        var round = plan.Rounds[0];
        round.RunClientsSequentially = "false";
        round.RampDuration = "1.4271294";
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = JsonSerializer.Deserialize<SaveWorkspacePlanRequest>(
            JsonSerializer.Serialize(new SaveWorkspacePlanRequest { Plan = plan }, options), options)!;

        var saved = await service.SaveAsync(null, request.Plan, CancellationToken.None);
        var loaded = await new WorkspacePlanService(Options, Metadata).GetAsync(saved.Id, CancellationToken.None);
        Assert.Equal("1.4271294", loaded.Plan.Rounds[0].RampDuration);
        Assert.Null(loaded.Plan.Rounds[0].ArrivalDelay);

        loaded.Plan.Rounds[0].ArrivalDelay = "0";
        var failure = await Assert.ThrowsAsync<ValidationException>(() => service.SaveAsync(saved.Id, loaded.Plan, CancellationToken.None));
        Assert.Contains(failure.Errors, error => error.PropertyName == "Rounds[0].RampDuration");
        Assert.Null((await service.GetAsync(saved.Id, CancellationToken.None)).Plan.Rounds[0].ArrivalDelay);
    }

    [Fact]
    public async Task Plans_PersistStageRampDurationAndRejectConflictingTiming()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var plan = CreatePlan();
        plan.Rounds[0].RunClientsSequentially = "false";
        plan.Rounds[0].Stages = [
            new StageDto { NumberOfClients = "2", ArrivalDelay = "100" },
            new StageDto { NumberOfClients = "3", RampDuration = "1.4271294", StartupDelay = "300" }
        ];
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var request = JsonSerializer.Deserialize<SaveWorkspacePlanRequest>(
            JsonSerializer.Serialize(new SaveWorkspacePlanRequest { Plan = plan }, options), options)!;
        var saved = await service.SaveAsync(null, request.Plan, CancellationToken.None);
        var restored = await new WorkspacePlanService(Options, Metadata).GetAsync(saved.Id, CancellationToken.None);
        Assert.Equal("1.4271294", restored.Plan.Rounds[0].Stages[1].RampDuration);
        Assert.Null(restored.Plan.Rounds[0].Stages[1].ArrivalDelay);
        restored.Plan.Rounds[0].Stages[1].ArrivalDelay = "0";
        var failure = await Assert.ThrowsAsync<ValidationException>(() => service.SaveAsync(saved.Id, restored.Plan, CancellationToken.None));
        Assert.Contains(failure.Errors, error => error.PropertyName == "Rounds[0].Stages[1].RampDuration");
    }

    [Fact]
    public async Task Plans_SaveAndReloadPreserveAdvancedFieldsAcrossWorkspaceJson()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var plan = CreatePlan();
        plan.Variables.Add(new VariableDto { Name = "Enabled", Value = "true", As = "Boolean" });
        plan.Environments.Add(new EnvironmentDto
        {
            Name = "Local",
            Variables = new List<VariableDto> { new() { Name = "Endpoint", Value = "https://example.test", As = "String" } }
        });
        var iteration = plan.Rounds[0].Iterations[0];
        iteration.Before = ["$prepare()"];
        iteration.After = ["$cleanup()"];
        iteration.SkipIf = "${Enabled} = false";
        iteration.FailureRules = [new()
        {
            Metric = "ErrorRate > 0.05", Expression = "${Enabled} = false", ErrorStatusCodes = ">= 500"
        }];
        iteration.TerminationRules = [new()
        {
            Expression = "${Metrics.Main.Request.Throughput.RPS} <= 40", GracePeriod = "00:00:10"
        }];
        iteration.HttpRequest.SkipIf = "${Login.StatusCode} = 401";
        iteration.HttpRequest.CaptureEveryResponse = "false";
        iteration.HttpRequest.Capture = new() { To = "Login", As = "Json", MakeGlobal = "false" };
        iteration.HttpRequest.Before = ["$prepareRequest()"];
        iteration.HttpRequest.After = ["$afterRequest()"];
        iteration.HttpRequest.Retry = new() { MaxRetries = "2", If = "${Enabled} = true" };

        var wire = JsonSerializer.Serialize(new SaveWorkspacePlanRequest { Plan = plan }, options);
        var request = JsonSerializer.Deserialize<SaveWorkspacePlanRequest>(wire, options)!;
        var created = await service.SaveAsync(null, request.Plan, CancellationToken.None);
        var loaded = await service.GetAsync(created.Id, CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(plan, options), JsonSerializer.Serialize(loaded.Plan, options));

        loaded.Plan.Name = "Edited test";
        loaded.Plan.Rounds[0].Iterations[0].HttpRequest.URL = "https://example.test/edited";
        var rule = loaded.Plan.Rounds[0].Iterations[0].FailureRules[0];
        rule.Metric = "ErrorRate > 0.1";
        loaded.Plan.Rounds[0].Iterations[0].FailureRules[0] = rule;
        var updatedWire = JsonSerializer.Serialize(new SaveWorkspacePlanRequest { Plan = loaded.Plan }, options);
        var update = JsonSerializer.Deserialize<SaveWorkspacePlanRequest>(updatedWire, options)!;
        await service.SaveAsync(created.Id, update.Plan, CancellationToken.None);

        var restored = await service.GetAsync(created.Id, CancellationToken.None);
        plan.Name = "Edited test";
        iteration.HttpRequest.URL = "https://example.test/edited";
        var expectedRule = iteration.FailureRules[0];
        expectedRule.Metric = "ErrorRate > 0.1";
        iteration.FailureRules[0] = expectedRule;
        Assert.Equal(JsonSerializer.Serialize(plan, options), JsonSerializer.Serialize(restored.Plan, options));
    }

    [Fact]
    public async Task Plans_RejectInvalidAndEmptyPlansWithoutWritingFiles()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var invalid = CreatePlan();
        invalid.Name = "../escape";
        await Assert.ThrowsAsync<ValidationException>(() => service.SaveAsync(null, invalid, CancellationToken.None));
        await Assert.ThrowsAsync<ValidationException>(() => service.SaveAsync(null,
            new PlanDto { Name = "Empty" }, CancellationToken.None));
        Assert.Empty((await service.ListAsync(CancellationToken.None)).Items);
    }

    [Theory]
    [InlineData(null, "json")]
    [InlineData("json", "json")]
    [InlineData("yaml", "yaml")]
    [InlineData("YAML", "yaml")]
    public async Task Plans_ExportFormatsPreservePlanAndStorage(string? requestedFormat, string expectedFormat)
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var plan = CreatePlan();
        var request = Assert.IsType<HttpRequestDto>(plan.Rounds[0].Iterations[0].HttpRequest);
        request.HttpMethod = "POST";
        request.ThinkTime = "125";
        request.Payload = new() { Type = Payload.PayloadType.Raw, Raw = "{\"message\":\"caf\u00e9\"}" };
        var saved = await service.SaveAsync(null, plan, CancellationToken.None);
        var path = Path.Combine(_directory, "plans", $"{saved.Id}.json");
        var original = await File.ReadAllBytesAsync(path);
        var controller = new WorkspacePlansController(service, new HarImportService());

        var result = Assert.IsType<FileContentResult>(requestedFormat == null
            ? await controller.Export(saved.Id, CancellationToken.None)
            : await controller.Export(saved.Id, CancellationToken.None, requestedFormat));

        Assert.Equal($"application/{expectedFormat}", result.ContentType);
        Assert.Equal($"{plan.Name}.{expectedFormat}", result.FileDownloadName);
        var content = Encoding.UTF8.GetString(result.FileContents);
        var restored = expectedFormat == "yaml"
            ? SerializationHelper.DeserializeFromYaml<PlanDto>(content)
            : SerializationHelper.Deserialize<PlanDto>(content);
        Assert.Equal(SerializationHelper.Serialize(plan), SerializationHelper.Serialize(restored));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Single((await service.ListAsync(CancellationToken.None)).Items);
    }

    [Theory]
    [InlineData("xml")]
    [InlineData("csv")]
    public async Task Plans_ExportRejectsUnsupportedFormats(string format)
    {
        var service = new Mock<IWorkspacePlanService>(MockBehavior.Strict);
        var controller = new WorkspacePlansController(service.Object, new HarImportService());

        var result = Assert.IsType<ObjectResult>(await controller.Export(Guid.NewGuid(), CancellationToken.None, format));

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("Use json or yaml.", Assert.IsType<ProblemDetails>(result.Value).Detail);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Plans_ExportUnknownIdPreservesNotFoundBehavior()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        var controller = new WorkspacePlansController(service, new HarImportService());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => controller.Export(Guid.NewGuid(), CancellationToken.None, "yaml"));
    }

    [Fact]
    public async Task Plans_UpdateUnknownIdDoesNotCreatePlan()
    {
        var service = new WorkspacePlanService(Options, Metadata);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.SaveAsync(Guid.NewGuid(), CreatePlan(), CancellationToken.None));
        Assert.Empty((await service.ListAsync(CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Runs_ReportInterruptedAfterHostRestartAndRetainSnapshot()
    {
        var id = Guid.NewGuid();
        var runDirectory = Path.Combine(_directory, "runs", id.ToString());
        Directory.CreateDirectory(runDirectory);
        var run = new WorkspaceRun(id, Guid.NewGuid(), "Original run", "Running", DateTimeOffset.UtcNow, null, null, 8009, CreatePlan());
        await File.WriteAllTextAsync(Path.Combine(runDirectory, "run.json"), JsonSerializer.Serialize(run, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var service = new WorkspaceRunService(new WorkspacePlanService(Options, Metadata), Options, NullLogger<WorkspaceRunService>.Instance, Metadata);

        var restored = await service.GetAsync(id, CancellationToken.None);

        Assert.Equal("Interrupted", restored.Run.State);
        Assert.Equal("Workspace test", restored.Run.Plan.Name);
        Assert.Single((await service.ListAsync(CancellationToken.None)).Items);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopAsync(id, CancellationToken.None));
    }

    [Theory]
    [InlineData("logs/lpslog.log")]
    [InlineData("diagnostics/custom.log")]
    [InlineData(null)]
    public async Task Runs_LogDownloadStreamsTheConfiguredEngineLog(string? configuredPath)
    {
        var id = Guid.NewGuid();
        var directory = Path.Combine(_directory, "runs", id.ToString());
        Directory.CreateDirectory(directory);
        var run = new WorkspaceRun(id, Guid.NewGuid(), "Logged run", "Completed",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 8009, CreatePlan());
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"),
            JsonSerializer.Serialize(run, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await File.WriteAllTextAsync(Path.Combine(directory, "settings.json"),
            JsonSerializer.Serialize(new { LPSAppSettings = new { FileLogger = new { LogFilePath = configuredPath } } }));
        var path = Path.Combine(directory, configuredPath ?? Path.Combine("logs", "lps-logs.log"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "Full engine log, not stdout.");
        var service = new WorkspaceRunService(new WorkspacePlanService(Options, Metadata), Options, NullLogger<WorkspaceRunService>.Instance, Metadata);

        var result = await new WorkspaceRunsController(service).Log(id, CancellationToken.None);

        Assert.Equal($"lps-{id}.log", result.FileDownloadName);
        Assert.Equal("text/plain; charset=utf-8", result.ContentType);
        using var reader = new StreamReader(Assert.IsType<FileStream>(result.FileStream));
        Assert.Equal("Full engine log, not stdout.", await reader.ReadToEndAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Runs_LogDownloadReportsMissingOrDisabledLogs(bool disabled, bool createLog)
    {
        var id = Guid.NewGuid();
        var directory = Path.Combine(_directory, "runs", id.ToString());
        Directory.CreateDirectory(directory);
        var run = new WorkspaceRun(id, Guid.NewGuid(), "No log", "Cancelled",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, 8009, CreatePlan());
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"),
            JsonSerializer.Serialize(run, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await File.WriteAllTextAsync(Path.Combine(directory, "settings.json"),
            JsonSerializer.Serialize(new { LPSAppSettings = new { FileLogger = new { LogFilePath = "lps.log", DisableFileLogging = disabled } } }));
        if (createLog) await File.WriteAllTextAsync(Path.Combine(directory, "lps.log"), "Not this run's output.");
        var service = new WorkspaceRunService(new WorkspacePlanService(Options, Metadata), Options, NullLogger<WorkspaceRunService>.Instance, Metadata);

        var error = await Assert.ThrowsAsync<KeyNotFoundException>(() => service.OpenLogAsync(id, CancellationToken.None));
        Assert.Contains(disabled ? "disabled" : "No LPS log", error.Message);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.OpenLogAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task Runs_LogDownloadDoesNotServeFilesOutsideTheRun()
    {
        var id = Guid.NewGuid();
        var directory = Path.Combine(_directory, "runs", id.ToString());
        Directory.CreateDirectory(directory);
        var run = new WorkspaceRun(id, Guid.NewGuid(), "External log", "Completed",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 8009, CreatePlan());
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"),
            JsonSerializer.Serialize(run, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await File.WriteAllTextAsync(Path.Combine(directory, "settings.json"),
            JsonSerializer.Serialize(new { LPSAppSettings = new { FileLogger = new { LogFilePath = "../other-run.log" } } }));
        await File.WriteAllTextAsync(Path.Combine(_directory, "runs", "other-run.log"), "External file");
        var service = new WorkspaceRunService(new WorkspacePlanService(Options, Metadata), Options, NullLogger<WorkspaceRunService>.Instance, Metadata);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.OpenLogAsync(id, CancellationToken.None));
    }

    [Fact]
    public async Task Runs_RejectUnavailableRunnerWithoutCreatingRun()
    {
        var plans = new WorkspacePlanService(Options, Metadata);
        var saved = await plans.SaveAsync(null, CreatePlan(), CancellationToken.None);
        var runs = new WorkspaceRunService(plans, Options, NullLogger<WorkspaceRunService>.Instance, Metadata);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runs.StartAsync(saved.Id, CancellationToken.None));

        Assert.Empty((await runs.ListAsync(CancellationToken.None)).Items);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => runs.GetAsync(Guid.NewGuid(), CancellationToken.None));
    }

    public static TheoryData<string[]> InvalidRoundSelections => new()
    {
        Array.Empty<string>(), new[] { "" }, new[] { " " }, new[] { "Unknown round" },
        new[] { "Round 1", "Unknown round" }, new string[] { null! }
    };

    [Theory]
    [MemberData(nameof(InvalidRoundSelections))]
    public async Task Runs_RejectInvalidRoundSelectionBeforeCreatingRun(string[] roundNames)
    {
        var plans = new WorkspacePlanService(Options, Metadata);
        var saved = await plans.SaveAsync(null, CreatePlan(), CancellationToken.None);
        var runs = new WorkspaceRunService(plans, Options, NullLogger<WorkspaceRunService>.Instance, Metadata);

        await Assert.ThrowsAsync<ArgumentException>(() => runs.StartAsync(saved.Id, CancellationToken.None, roundNames));

        Assert.Empty((await runs.ListAsync(CancellationToken.None)).Items);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_directory, "runs")));
    }

    [Fact]
    public async Task Runs_ControllerForwardsScopeAndReturnsCreatedLocation()
    {
        var planId = Guid.NewGuid();
        var names = new[] { "Round 1", "Round 2" };
        using var cancellation = new CancellationTokenSource();
        const string environmentName = "Development";
        var run = new WorkspaceRun(Guid.NewGuid(), planId, "Test", "Preparing", DateTimeOffset.UtcNow,
            null, null, 8009, CreatePlan(), names, environmentName);
        var service = new Mock<IWorkspaceRunService>(MockBehavior.Strict);
        service.Setup(value => value.StartAsync(planId, cancellation.Token, names, environmentName)).ReturnsAsync(run);

        var result = await new WorkspaceRunsController(service.Object).Start(
            new StartWorkspaceRunRequest(planId, names, environmentName), cancellation.Token);

        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        Assert.Equal(nameof(WorkspaceRunsController.Get), created.ActionName);
        Assert.Equal(run.Id, created.RouteValues!["id"]);
        Assert.Same(run, created.Value);
        service.VerifyAll();
    }

    public static TheoryData<string[]?> RoundSelections => new()
    {
        null, new[] { "Second round" }, new[] { "THIRD ROUND", "first round", "First round" },
        new[] { "First round", "Second round", "Third round" }
    };

    [Theory]
    [MemberData(nameof(RoundSelections))]
    public async Task Runs_ExecuteSelectedRoundsThroughCliAndRetainFullPlan(string[]? roundNames)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var target = new HttpListener();
        target.Prefixes.Add($"http://127.0.0.1:{port}/");
        target.Start();
        var requests = new ConcurrentQueue<string>();
        var environmentHeaders = new ConcurrentQueue<(string? Value, string? Fallback)>();
        var server = Task.Run(async () =>
        {
            try
            {
                while (target.IsListening)
                {
                    var context = await target.GetContextAsync();
                    if (context.Request.Headers["X-Round-Scope-Test"] == "workload")
                    {
                        requests.Enqueue(context.Request.Url!.AbsolutePath);
                        environmentHeaders.Enqueue((context.Request.Headers["X-Environment-Value"], context.Request.Headers["X-Global-Fallback"]));
                    }
                    context.Response.StatusCode = 200;
                    context.Response.Close();
                }
            }
            catch (HttpListenerException) when (!target.IsListening) { }
            catch (ObjectDisposedException) when (!target.IsListening) { }
        });
        var options = Options with { RunnerAssemblyPath = typeof(WorkspaceRunService).Assembly.Location };
        var plans = new WorkspacePlanService(options, Metadata);
        var plan = CreatePlan();
        plan.Variables = [new() { Name = "Target", Value = "global" }, new() { Name = "Fallback", Value = "inherited" }];
        plan.Environments = [new() { Name = "Local env & QA", Variables = [new() { Name = "Target", Value = "local" }] }];
        plan.Rounds = new[] { "First", "Second", "Third" }.Select(name => new RoundDto
        {
            Name = $"{name} round", NumberOfClients = "1", RunInParallel = "false",
            Iterations = new[] { 1, 2 }.Select(index => new HttpIterationDto
            {
                Name = $"{name} request {index}", Mode = "R", RequestCount = "1",
                HttpRequest = new HttpRequestDto
                {
                    URL = $"http://127.0.0.1:{port}/{name.ToLowerInvariant()}/{index}", HttpMethod = "GET",
                    HttpHeaders = new()
                    {
                        ["X-Round-Scope-Test"] = "workload", ["X-Environment-Value"] = "${Target}", ["X-Global-Fallback"] = "${Fallback}"
                    }
                }
            }).ToList()
        }).ToList();
        var saved = await plans.SaveAsync(null, plan, CancellationToken.None);
        var runs = new WorkspaceRunService(plans, options, NullLogger<WorkspaceRunService>.Instance, Metadata);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var environmentName = roundNames == null ? null : "local ENV & qa";
            var started = await runs.StartAsync(saved.Id, timeout.Token, roundNames, environmentName);
            await Assert.ThrowsAsync<InvalidOperationException>(() => runs.OpenLogAsync(started.Id, timeout.Token));
            WorkspaceRunDetails details;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            do
            {
                await timer.WaitForNextTickAsync(timeout.Token);
                details = await runs.GetAsync(started.Id, timeout.Token);
            } while (WorkspaceRunService.IsActive(details.Run.State));

            Assert.True(details.Run.State == "Completed", string.Join("\n", details.Logs));
            var selected = plan.Rounds.Where(round => roundNames == null || roundNames.Contains(round.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
            Assert.Equal(selected.SelectMany(round => round.Iterations.Select(iteration => new Uri(iteration.HttpRequest.URL).AbsolutePath)), requests);
            Assert.Equal(roundNames == null ? null : selected.Select(round => round.Name).ToArray(), details.Run.RoundNames);
            Assert.All(environmentHeaders, headers =>
            {
                Assert.Equal(environmentName == null ? "global" : "local", headers.Value);
                Assert.Equal("inherited", headers.Fallback);
            });
            Assert.Equal(environmentName == null ? null : "Local env & QA", details.Run.EnvironmentName);
            Assert.Equal(3, details.Run.Plan.Rounds.Count);
            Assert.Equal(3, (await plans.GetAsync(saved.Id, timeout.Token)).Plan.Rounds.Count);
            var restored = await new WorkspaceRunService(plans, options, NullLogger<WorkspaceRunService>.Instance, Metadata).GetAsync(started.Id, timeout.Token);
            Assert.Equal(details.Run.RoundNames, restored.Run.RoundNames);
            Assert.Equal(details.Run.EnvironmentName, restored.Run.EnvironmentName);
            Assert.Equal("global", restored.Run.Plan.Variables[0].Value);
            Assert.Equal("local", restored.Run.Plan.Environments[0].Variables[0].Value);
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ((IHostedService)runs).StopAsync(shutdown.Token);
            target.Stop();
            await server;
        }
    }

    [Fact]
    public async Task Runs_RetainCumulativeSnapshotsWithDistinctRoundNamesAndExcludeWindows()
    {
        var id = Guid.NewGuid();
        var directory = Path.Combine(_directory, "runs", id.ToString());
        Directory.CreateDirectory(directory);
        var run = new WorkspaceRun(id, Guid.NewGuid(), "Completed run", "Completed", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 8009, CreatePlan());
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"), JsonSerializer.Serialize(run, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        foreach (var round in new[] { "First", "Second" })
        {
            var metricDirectory = Path.Combine(directory, "Metrics", "Plan", round);
            Directory.CreateDirectory(metricDirectory);
            await File.WriteAllTextAsync(Path.Combine(metricDirectory, "Request_Throughput.json"),
                "[{\"IsFinal\":false,\"Metric\":{\"RequestsCount\":1}},{\"IsFinal\":true,\"Metric\":{\"RequestsCount\":10}}]");
            await File.WriteAllTextAsync(Path.Combine(metricDirectory, "Request_Windowed_Throughput.json"),
                "[{\"WindowSequence\":1,\"Metric\":{\"RequestsCount\":3}},{\"WindowSequence\":2,\"Metric\":{\"RequestsCount\":7}}]");
        }
        var service = new WorkspaceRunService(new WorkspacePlanService(Options, Metadata), Options, NullLogger<WorkspaceRunService>.Instance, Metadata);

        var details = await service.GetAsync(id, CancellationToken.None);

        Assert.Equal(2, details.Metrics.Count);
        Assert.Equal(2, details.Metrics.Select(metric => metric.Name).Distinct().Count());
        Assert.All(details.Metrics, metric =>
        {
            Assert.True(metric.Snapshot.GetProperty("IsFinal").GetBoolean());
            Assert.Equal(10, metric.Snapshot.GetProperty("Metric").GetProperty("RequestsCount").GetInt32());
        });
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task Runs_RetainCumulativeHostSnapshotsAcrossReloads(string state)
    {
        var id = Guid.NewGuid();
        var directory = Path.Combine(_directory, "runs", id.ToString());
        var metricDirectory = Path.Combine(directory, "Metrics", "Plan");
        Directory.CreateDirectory(metricDirectory);
        var run = new WorkspaceRun(id, Guid.NewGuid(), "Finished run", state, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 8009, CreatePlan());
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"), JsonSerializer.Serialize(run, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await File.WriteAllTextAsync(Path.Combine(metricDirectory, "1_HostCumulative.json"),
            "[{\"HostKey\":{\"Scheme\":\"https\",\"Host\":\"example.com\",\"Port\":443},\"ExecutionStatus\":\"Completed\",\"IsFinal\":true,\"Throughput\":{\"RequestsCount\":10},\"Duration\":{\"TotalTime\":{\"P95\":42}}}]");
        await File.WriteAllTextAsync(Path.Combine(metricDirectory, "1_Windowed_Host.json"), "[{\"WindowSequence\":1}]");

        var service = new WorkspaceRunService(new WorkspacePlanService(Options, Metadata), Options, NullLogger<WorkspaceRunService>.Instance, Metadata);
        var details = await service.GetAsync(id, CancellationToken.None);
        var snapshot = Assert.Single(details.Metrics).Snapshot;

        Assert.Equal(state, details.Run.State);
        Assert.Equal("example.com", snapshot.GetProperty("HostKey").GetProperty("Host").GetString());
        Assert.True(snapshot.GetProperty("IsFinal").GetBoolean());
        Assert.Equal(10, snapshot.GetProperty("Throughput").GetProperty("RequestsCount").GetInt32());
        Assert.Equal(42, snapshot.GetProperty("Duration").GetProperty("TotalTime").GetProperty("P95").GetInt32());
        var restored = await new WorkspaceRunService(new WorkspacePlanService(Options, Metadata), Options, NullLogger<WorkspaceRunService>.Instance, Metadata).GetAsync(id, CancellationToken.None);
        Assert.Equal(snapshot.GetRawText(), Assert.Single(restored.Metrics).Snapshot.GetRawText());
    }

    [Fact]
    public async Task OrderedPages_SaveReloadAndDeepCopyPreservePathsAndIndependentSettings()
    {
        var plan = CreatePlan();
        var iteration = plan.Rounds[0].Iterations[0];
        iteration.HttpRequest = null;
        iteration.BaseUrl = "https://example.com/api";
        iteration.HttpRequests = new List<HttpRequestDto>
        {
            new() { Name = "Login", URL = "/login", HttpMethod = "POST", ThinkTime = "80", CaptureEveryResponse = "false", Capture = new() { To = "Login", As = "Json" } },
            new() { Name = "Cart", URL = "/cart", HttpMethod = "GET", ThinkTime = "120", HttpHeaders = new() { ["Authorization"] = "Bearer ${Login.Body.token}" } }
        };
        var service = new WorkspacePlanService(Options, Metadata);

        var saved = await service.SaveAsync(null, plan, CancellationToken.None);
        var reloaded = await service.GetAsync(saved.Id, CancellationToken.None);
        var result = reloaded.Plan.Rounds[0].Iterations[0];
        Assert.Null(result.HttpRequest);
        Assert.NotNull(result.HttpRequests);
        Assert.Equal(new[] { "/login", "/cart" }, result.HttpRequests!.Select(request => request.URL));
        Assert.Equal("false", result.HttpRequests[0].CaptureEveryResponse);
        result.DeepCopy(out var copy);
        Assert.NotNull(copy.HttpRequests);
        Assert.Equal("false", copy.HttpRequests![0].CaptureEveryResponse);
        Assert.Equal(new[] { "80", "120" }, copy.HttpRequests.Select(request => request.ThinkTime));
        copy.HttpRequests[0].ThinkTime = "500";
        Assert.Equal("80", result.HttpRequests[0].ThinkTime);
        copy.HttpRequests![1].HttpHeaders["Authorization"] = "changed";
        Assert.Equal("Bearer ${Login.Body.token}", result.HttpRequests[1].HttpHeaders["Authorization"]);
        Assert.Equal("https://example.com/api/login",
            LPS.UI.Core.BuildServices.LPSIteration.IterationRequests.Resolve(result, null)[0].URL);
    }

    [Theory]
    [InlineData("//other.example.com/cart")]
    [InlineData("ftp://other.example.com/cart")]
    [InlineData("/cart\\other")]
    [InlineData("")]
    public async Task OrderedPages_SaveRejectsInvalidPageUrls(string path)
    {
        var plan = CreatePlan();
        var iteration = plan.Rounds[0].Iterations[0];
        iteration.BaseUrl = "https://example.com";
        iteration.HttpRequest = null;
        iteration.HttpRequests = new() { new() { URL = path, HttpMethod = "GET" } };
        await Assert.ThrowsAsync<ValidationException>(() => new WorkspacePlanService(Options, Metadata).SaveAsync(null, plan, CancellationToken.None));
    }

    [Theory]
    [InlineData(null, null, "https://first.example/login", "https://first.example/login")]
    [InlineData("https://first.example/api", "https://round.example/v1", "/login", "https://first.example/api/login")]
    [InlineData("", "https://round.example/v1", "/login", "https://round.example/v1/login")]
    public async Task OrderedPages_SaveAndResolvePreserveAbsoluteOverridesAndRoundCompatibility(
        string? baseUrl, string? roundBaseUrl, string firstUrl, string expectedFirst)
    {
        var plan = CreatePlan();
        plan.Rounds[0].BaseUrl = roundBaseUrl;
        var iteration = plan.Rounds[0].Iterations[0];
        iteration.BaseUrl = baseUrl;
        iteration.HttpRequest = null;
        iteration.HttpRequests = new()
        {
            new() { Name = "Login", URL = firstUrl, HttpMethod = "GET" },
            new() { Name = "Cart", URL = "https://other.example/cart?item=1", HttpMethod = "GET" }
        };
        var service = new WorkspacePlanService(Options, Metadata);
        var saved = await service.SaveAsync(null, plan, CancellationToken.None);
        var restored = await service.GetAsync(saved.Id, CancellationToken.None);
        Assert.Equal(roundBaseUrl, restored.Plan.Rounds[0].BaseUrl);
        var requests = LPS.UI.Core.BuildServices.LPSIteration.IterationRequests.Resolve(
            restored.Plan.Rounds[0].Iterations[0], restored.Plan.Rounds[0].BaseUrl);
        Assert.Equal(new[] { expectedFirst, "https://other.example/cart?item=1" }, requests.Select(request => request.URL));
        Assert.Equal(firstUrl, restored.Plan.Rounds[0].Iterations[0].HttpRequests![0].URL);
    }

    [Fact]
    public async Task OrderedPages_PreviewUsesCapturedResponsesAndDoesNotMutateDraft()
    {
        var requests = new List<(string Url, string? Authorization)>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, token) =>
            {
                requests.Add((request.RequestUri!.AbsoluteUri,
                    request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"captured-token\",\"next\":\"https://receipts.example/receipt\"}",
                        Encoding.UTF8, "application/json")
                });
            });
        var iteration = new HttpIterationDto
        {
            Name = "Sequence", HttpRequest = null, BaseUrl = "https://example.com",
            HttpRequests = new()
            {
                new() { URL = "/login", HttpMethod = "POST", HttpVersion = "1.1", Capture = new() { To = "Login", As = "Json" } },
                new() { URL = "https://shop.example/cart", HttpMethod = "GET", HttpVersion = "1.1", HttpHeaders = new() { ["Authorization"] = "Bearer ${Login.Body.token}" }, Capture = new() { To = "Cart", As = "Json" } },
                new() { URL = "${Cart.Body.next}", HttpMethod = "GET", HttpVersion = "1.1" }
            }
        };
        var service = CreateRequestService(handler.Object);

        var results = await service.SendAsync(iteration, CancellationToken.None);

        Assert.Equal(3, results.Count);
        Assert.Equal(new[] { "https://example.com/login", "https://shop.example/cart", "https://receipts.example/receipt" }, requests.Select(request => request.Url));
        Assert.Equal(requests.Select(request => request.Url), results.Select(result => result.Request!.Url));
        Assert.Equal("Bearer captured-token", requests[1].Authorization);
        Assert.Equal("Bearer captured-token", results[1].Request!.Headers["Authorization"].Single());
        Assert.Empty(results[2].Request!.Body);
        Assert.Equal("Bearer ${Login.Body.token}", iteration.HttpRequests[1].HttpHeaders["Authorization"]);
    }

    [Fact]
    public async Task Expressions_PreviewSharesRuntimeOrderCapturesAndSessionVariablesAcrossPages()
    {
        var sent = new List<string>();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((message, _) =>
            {
                var path = message.RequestUri!.AbsolutePath;
                sent.Add(path);
                var expected = path switch
                {
                    "/first" => "2",
                    "/error" => "42",
                    "/last" => "84",
                    "/isolated" => "stage:${Stage}",
                    _ => throw new InvalidOperationException("A skipped page must not be sent.")
                };
                Assert.Equal(expected, message.Headers.GetValues("X-Stage").Single());
                return Task.FromResult(new HttpResponseMessage(path == "/error" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":42}", Encoding.UTF8, "application/json")
                });
            });
        var iteration = new HttpIterationDto
        {
            Name = "Expressions", HttpRequest = null,
            Before = ["${setvariableif(variable=Stage, condition=true, value=1, as=int)}"],
            SkipIf = "${Stage} = -1",
            HttpRequests =
            [
                new() {
                    Name = "First", URL = "https://example.test/first", HttpMethod = "GET",
                    Before = ["${setvariableif(variable=Stage, condition=${Stage} = 1, value=2, default=999, as=int)}"],
                    HttpHeaders = new() { ["X-Stage"] = "${Stage}" },
                    Capture = new() { To = "First", As = "Json" },
                    After = ["${setvariableif(variable=Stage, condition=true, value=${First.Body.id}, as=int)}"]
                },
                new() {
                    Name = "Skipped", URL = "https://example.test/skipped", HttpMethod = "GET",
                    ThinkTime = int.MaxValue.ToString(),
                    Before = ["${setvariableif(variable=SkipPage, condition=${Stage} = 42, value=true, default=false, as=bool)}"],
                    SkipIf = "${SkipPage}",
                    After = ["${setvariableif(variable=Stage, condition=true, value=999, as=int)}"]
                },
                new() {
                    Name = "Error", URL = "https://example.test/error", HttpMethod = "GET",
                    HttpHeaders = new() { ["X-Stage"] = "${Stage}" },
                    After = ["${setvariableif(variable=Stage, condition=true, value=84, as=int)}"]
                },
                new() { Name = "Last", URL = "https://example.test/last", HttpMethod = "GET",
                    HttpHeaders = new() { ["X-Stage"] = "${Stage}" } }
            ]
        };
        var original = JsonSerializer.Serialize(iteration);
        var service = CreateRequestService(handler.Object);
        var results = await service.SendAsync(iteration, [new() { Name = "Stage", Value = "0", As = "Int" }], CancellationToken.None);

        Assert.Equal(new[] { "/first", "/error", "/last" }, sent);
        Assert.Equal(new int?[] { 200, null, 500, 200 }, results.Select(result => result.StatusCode));
        Assert.True(results[1].Skipped);
        Assert.Null(results[1].Request);
        Assert.Contains("${SkipPage}", results[1].SkipReason);
        Assert.Equal(original, JsonSerializer.Serialize(iteration));

        await service.SendAsync(new HttpRequestDto
        {
            URL = "https://example.test/isolated", HttpMethod = "GET",
            HttpHeaders = new() { ["X-Stage"] = "stage:${Stage}" }
        }, CancellationToken.None);
        Assert.Equal("/isolated", sent[^1]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Expressions_SingleAndSequenceChecksRunBeforeThenSkipAndOnlyRunAfterWhenExecuted(
        bool sequence, bool skip)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK));
        var diagnostics = new Mock<Microsoft.Extensions.Logging.ILogger<WorkspaceRequestService>>();
        var service = CreateRequestService(handler.Object, diagnostics.Object);
        var before = new List<string> { $"${{setvariableif(variable=SkipCheck, condition=true, value={skip.ToString().ToLowerInvariant()}, as=bool)}}" };
        var request = new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET",
            ThinkTime = skip ? int.MaxValue.ToString() : null,
            ClientCertificatePath = skip ? "${MissingPreviewCertificate}" : null
        };
        IReadOnlyList<WorkspaceRequestResult> results;
        if (sequence)
        {
            results = await service.SendAsync(new HttpIterationDto
            {
                Name = "Sequence", HttpRequest = null, HttpRequests = [request, request],
                Before = before, SkipIf = "${SkipCheck}", After = ["${AfterCheckMarker}"]
            }, CancellationToken.None);
        }
        else
        {
            request.Before = before;
            request.SkipIf = "${SkipCheck}";
            request.After = ["${AfterCheckMarker}"];
            results = [await service.SendAsync(request, CancellationToken.None)];
        }
        Assert.All(results, result =>
        {
            Assert.Equal(skip, result.Skipped);
            Assert.Equal(skip ? null : (int?)200, result.StatusCode);
            if (skip)
            {
                Assert.Null(result.Request);
                Assert.Contains("skipIf", result.SkipReason);
                var json = JsonSerializer.SerializeToElement(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                Assert.True(json.GetProperty("skipped").GetBoolean());
                Assert.Equal(JsonValueKind.Null, json.GetProperty("statusCode").ValueKind);
            }
        });
        Assert.Equal(!skip, diagnostics.Invocations.Any(invocation => invocation.Method.Name == "Log"
            && invocation.Arguments[2]?.ToString()?.Contains("AfterCheckMarker") == true));
        handler.Protected().Verify("SendAsync", Times.Exactly(skip ? 0 : results.Count),
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(false, "http")]
    [InlineData(true, "http")]
    [InlineData(false, "transport")]
    [InlineData(true, "transport")]
    [InlineData(false, "timeout")]
    [InlineData(true, "timeout")]
    public async Task Retries_PreviewRecoversAndShowsOnlyTheFinalExchange(bool sequence, string failure)
    {
        var attempts = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((_, _) =>
            {
                if (++attempts == 1)
                {
                    if (failure == "transport")
                        return Task.FromException<HttpResponseMessage>(new HttpRequestException("Initial transport failure."));
                    if (failure == "timeout")
                        return Task.FromException<HttpResponseMessage>(new TaskCanceledException("Initial timeout."));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("old") });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("final") });
            });
        var diagnostics = new Mock<Microsoft.Extensions.Logging.ILogger<WorkspaceRequestService>>();
        var service = CreateRequestService(handler.Object, diagnostics.Object);
        var request = new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET",
            Retry = new() { MaxRetries = "1", DelayInMs = "1" }
        };
        var original = JsonSerializer.Serialize(request);
        var result = sequence
            ? Assert.Single(await service.SendAsync(new HttpIterationDto
            {
                Name = "Retry", HttpRequest = null, HttpRequests = [request]
            }, CancellationToken.None))
            : await service.SendAsync(request, CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal("final", result.Body);
        Assert.Equal("https://example.test/", result.Request!.Url);
        Assert.Equal(original, JsonSerializer.Serialize(request));
        Assert.Contains(diagnostics.Invocations, invocation => invocation.Method.Name == "Log"
            && invocation.Arguments[2]?.ToString()?.Contains("Attempt: 2 - Response received") == true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retries_SequenceSharesConfiguredCaptureFreshnessAndRunsExpressionsOnce(bool refresh)
    {
        var attempts = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((message, _) =>
            {
                if (message.RequestUri!.AbsolutePath == "/login")
                {
                    Assert.Equal("1", message.Headers.GetValues("X-Stage").Single());
                    attempts++;
                    return Task.FromResult(new HttpResponseMessage(attempts == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"token\":\"token-{attempts}\"}}", Encoding.UTF8, "application/json")
                    });
                }
                Assert.Equal("/next", message.RequestUri.AbsolutePath);
                Assert.Equal("2", message.Headers.GetValues("X-Stage").Single());
                Assert.Equal(refresh ? "token-2" : "token-1", message.Headers.GetValues("X-Token").Single());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });
        var results = await CreateRequestService(handler.Object).SendAsync(new HttpIterationDto
        {
            Name = "Retry captures", HttpRequest = null,
            HttpRequests =
            [
                new() {
                    Name = "Login", URL = "https://example.test/login", HttpMethod = "GET",
                    Before = ["${setvariableif(variable=Stage, condition=true, value=${Stage}+1, as=int)}"],
                    After = ["${setvariableif(variable=Stage, condition=true, value=${Stage}+1, as=int)}"],
                    HttpHeaders = new() { ["X-Stage"] = "${Stage}" },
                    Capture = new() { To = "Login", As = "Json" }, CaptureEveryResponse = refresh.ToString(),
                    Retry = new() { If = "${Login.StatusCode} >= 500", MaxRetries = "2", DelayInMs = "1" }
                },
                new() {
                    URL = "https://example.test/next", HttpMethod = "GET",
                    HttpHeaders = new() { ["X-Stage"] = "${Stage}", ["X-Token"] = "${Login.Body.token}" }
                }
            ]
        }, [new() { Name = "Stage", Value = "0", As = "Int" }], CancellationToken.None);

        Assert.Equal(refresh ? 2 : 3, attempts);
        Assert.Equal(2, results.Count);
        Assert.Equal(200, results[0].StatusCode);
        Assert.Equal($"{{\"token\":\"token-{attempts}\"}}", results[0].Body);
        Assert.Equal(refresh ? "token-2" : "token-1", results[1].Request!.Headers["X-Token"].Single());
        Assert.NotNull(results[0].ResolvedVariables);
        Assert.Equal(attempts, results[0].ResolvedVariables.Count(value => value.Expression == "${Login.StatusCode}"));
        Assert.Contains(results[1].ResolvedVariables!, value =>
            value.Expression == "${Login.Body.token}" && value.Value == (refresh ? "token-2" : "token-1"));
        Assert.DoesNotContain(results[0].ResolvedVariables, value => value.Expression == "${Login.Body.token}");
    }

    [Theory]
    [InlineData(200)]
    [InlineData(503)]
    public async Task Retries_ExhaustionReturnsTheFinalHttpResponseEvenWhenRetryIfIsOmitted(int status)
    {
        var attempts = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent($"attempt-{++attempts}") });
        var result = await CreateRequestService(handler.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET",
            Retry = new() { MaxRetries = "2", DelayInMs = "1", Strategy = "Exponential", MaxDelayInMs = "2" }
        }, CancellationToken.None);

        Assert.Equal(3, attempts);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal("attempt-3", result.Body);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Retries_SequenceKeepsOtherResponsesWhenTheFinalAttemptFails(bool initialResponse, bool timeout)
    {
        var attempts = 0;
        var sent = new List<string>();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((message, _) =>
            {
                var path = message.RequestUri!.AbsolutePath;
                sent.Add(path);
                if (path == "/first")
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"token":"keep-me"}""", Encoding.UTF8, "application/json")
                    });
                if (path == "/last")
                {
                    Assert.Equal("keep-me", message.Headers.GetValues("X-Token").Single());
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("last") });
                }
                Assert.Equal("/failed", path);
                if (++attempts == 1 && initialResponse)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("old") });
                return Task.FromException<HttpResponseMessage>(timeout
                    ? new TaskCanceledException("Test timeout.")
                    : new HttpRequestException($"Transport failure {attempts}."));
            });
        var results = await CreateRequestService(handler.Object).SendAsync(new HttpIterationDto
        {
            Name = "Retry failure", HttpRequest = null,
            HttpRequests =
            [
                new() { URL = "https://example.test/first", HttpMethod = "GET", Capture = new() { To = "First", As = "Json" } },
                new() { URL = "https://example.test/failed", HttpMethod = "GET", Retry = new() { MaxRetries = "2", DelayInMs = "1" } },
                new() { URL = "https://example.test/last", HttpMethod = "GET", HttpHeaders = new() { ["X-Token"] = "${First.Body.token}" } }
            ]
        }, CancellationToken.None);

        Assert.Equal(new[] { "/first", "/failed", "/failed", "/failed", "/last" }, sent);
        Assert.Collection(results,
            first =>
            {
                Assert.Equal(200, first.StatusCode);
                Assert.Contains("keep-me", first.Body);
            },
            failed =>
            {
                Assert.Null(failed.StatusCode);
                Assert.False(failed.Skipped);
                Assert.Empty(failed.Body);
                Assert.Equal(timeout ? "The API request timed out."
                    : "The target API could not be reached or returned an invalid response.", failed.Error);
            },
            last =>
            {
                Assert.Equal(201, last.StatusCode);
                Assert.Equal("last", last.Body);
            });
    }

    [Fact]
    public async Task Retries_PreviewStopIfWinsBeforeEvaluatingRetryIf()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var result = await CreateRequestService(handler.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET",
            Retry = new() { StopIf = "true", If = "invalid expression =", MaxRetries = "2", DelayInMs = "1" }
        }, CancellationToken.None);

        Assert.Equal(503, result.StatusCode);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Retries_CancellingPreviewDuringBackoffStopsAttemptsAndAfter()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var diagnostics = new Mock<Microsoft.Extensions.Logging.ILogger<WorkspaceRequestService>>();
        using var cancellation = new CancellationTokenSource();
        var send = CreateRequestService(handler.Object, diagnostics.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET", After = ["${AfterRetryMarker}"],
            Retry = new() { MaxRetries = "2", DelayInMs = int.MaxValue.ToString() }
        }, cancellation.Token);
        Assert.False(send.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
        Assert.DoesNotContain(diagnostics.Invocations, invocation => invocation.Method.Name == "Log"
            && invocation.Arguments[2]?.ToString()?.Contains("AfterRetryMarker") == true);
    }

    [Fact]
    public async Task Retries_PreviewLatencyDescribesTheFinalAttemptNotThinkTimeOrPreviousAttempts()
    {
        var attempts = 0;
        var elapsed = Stopwatch.StartNew();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (_, token) =>
            {
                if (++attempts == 1) await Task.Delay(250, token);
                return new HttpResponseMessage(attempts == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
            });
        var result = await CreateRequestService(handler.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET", ThinkTime = "200",
            Retry = new() { MaxRetries = "1", DelayInMs = "200" }
        }, CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.True(elapsed.Elapsed.TotalMilliseconds >= 618);
        Assert.True(result.ElapsedMilliseconds < 200, "Preview latency must describe only the final HTTP attempt.");
    }

    [Theory]
    [InlineData(false, "0", "Fixed", "1", "")]
    [InlineData(true, "0", "Fixed", "1", "")]
    [InlineData(false, "1", "Unknown", "1", "")]
    [InlineData(true, "1", "Unknown", "1", "")]
    [InlineData(false, "1", "Fixed", "0", "")]
    [InlineData(false, "1", "Exponential", "5", "2")]
    public async Task Retries_InvalidPreviewPoliciesAreRejectedBeforeSending(
        bool sequence, string maximum, string strategy, string delay, string cap)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var service = CreateRequestService(handler.Object);
        var request = new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET",
            Retry = new() { MaxRetries = maximum, Strategy = strategy, DelayInMs = delay, MaxDelayInMs = cap }
        };
        await Assert.ThrowsAsync<ValidationException>(async () =>
        {
            if (sequence)
                await service.SendAsync(new HttpIterationDto
                {
                    Name = "Invalid retry", HttpRequest = null, HttpRequests = [request]
                }, CancellationToken.None);
            else
                await service.SendAsync(request, CancellationToken.None);
        });
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Expressions_TransportFailureRunsAfterButCancellationDoesNot(bool cancel, bool timeout)
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((_, token) =>
            {
                if (cancel)
                {
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                if (timeout) throw new TaskCanceledException("Test request timeout.");
                throw new HttpRequestException("Test transport failure.");
            });
        var diagnostics = new Mock<Microsoft.Extensions.Logging.ILogger<WorkspaceRequestService>>();
        var send = CreateRequestService(handler.Object, diagnostics.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET", After = ["${AfterFailureMarker}"]
        }, cancellation.Token);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        else if (timeout)
            await Assert.ThrowsAsync<TimeoutException>(() => send);
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => send);
        Assert.Equal(!cancel, diagnostics.Invocations.Any(invocation => invocation.Method.Name == "Log"
            && invocation.Arguments[2]?.ToString()?.Contains("AfterFailureMarker") == true));
    }

    [Fact]
    public async Task OrderedPages_PreviewShowsResolvedSentUrlHeadersAndBodyEvenForHttpErrors()
    {
        const string body = "{\"userId\":1,\"username\":\"Bret\"}";
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
            {
                if (request.RequestUri!.AbsolutePath == "/users/1")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"id\":1,\"username\":\"Bret\"}", Encoding.UTF8, "application/json")
                    };
                Assert.Equal("https://echo.example/post?userId=1", request.RequestUri.AbsoluteUri);
                Assert.Equal("1", request.Headers.GetValues("X-User-Id").Single());
                Assert.Equal(body, await request.Content!.ReadAsStringAsync(token));
                return new HttpResponseMessage(HttpStatusCode.PaymentRequired);
            });
        var iteration = new HttpIterationDto
        {
            Name = "CaptureChain", HttpRequest = null,
            HttpRequests =
            [
                new() { Name = "FetchUser", URL = "https://users.example/users/1", HttpMethod = "GET", Capture = new() { To = "UserResponse", As = "Json" } },
                new() {
                    Name = "EchoPost", URL = "https://echo.example/post?userId=${UserResponse.Body.id}", HttpMethod = "POST",
                    HttpHeaders = new() { ["Content-Type"] = "application/json", ["X-User-Id"] = "${UserResponse.Body.id}" },
                    Payload = new() { Type = Payload.PayloadType.Raw, Raw = "{\"userId\":${UserResponse.Body.id},\"username\":\"${UserResponse.Body.username}\"}" }
                }
            ]
        };
        var service = CreateRequestService(handler.Object,
            configureClient: client => client.DefaultRequestHeaders.Add("X-Client-Default", "present"));
        var results = await service.SendAsync(iteration, CancellationToken.None);
        var result = results[1];
        var sent = Assert.IsType<WorkspaceSentRequest>(result.Request);
        Assert.Equal(402, result.StatusCode);
        Assert.Equal(0, result.BodyBytes);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("https://echo.example/post?userId=1", sent.Url);
        Assert.Equal("1", sent.Headers["X-User-Id"].Single());
        Assert.Equal("present", sent.Headers["X-Client-Default"].Single());
        Assert.Equal("application/json", sent.Headers["Content-Type"].Single());
        Assert.Equal(body, sent.Body);
        Assert.Equal(Encoding.UTF8.GetBytes(body), Convert.FromBase64String(sent.BodyBase64!));
        Assert.Equal(Encoding.UTF8.GetByteCount(body), sent.TotalBodyBytes);
        Assert.Contains("${UserResponse.Body.id}", iteration.HttpRequests[1].Payload.Raw);
        handler.Protected().Verify("SendAsync", Times.Exactly(2), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1024 * 1024)]
    [InlineData(1024 * 1024 + 1)]
    public async Task Request_SentBodyPreviewIsBoundedWithoutTruncatingTheOutboundBody(int size)
    {
        var raw = new string('x', size);
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
            {
                Assert.Equal(raw, await request.Content!.ReadAsStringAsync(token));
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        var result = await CreateRequestService(handler.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://echo.example/post", HttpMethod = "POST",
            Payload = new() { Type = Payload.PayloadType.Raw, Raw = raw }
        }, CancellationToken.None);
        var sent = Assert.IsType<WorkspaceSentRequest>(result.Request);
        Assert.Equal(Math.Min(size, 1024 * 1024), sent.BodyBytes);
        Assert.Equal(size, sent.TotalBodyBytes);
        Assert.Equal(size > 1024 * 1024, sent.Truncated);
        Assert.Equal(raw[..sent.BodyBytes], sent.Body);
        Assert.Equal(Encoding.UTF8.GetBytes(sent.Body), Convert.FromBase64String(sent.BodyBase64!));
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(402, "")]
    [InlineData(500, "private-response-value")]
    [InlineData(200, "{}")]
    public async Task OrderedPages_PreviewSendsDependentRequestWithEmptyCaptureFallback(
        int statusCode, string responseBody)
    {
        var sent = new List<string>();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                sent.Add(path);
                if (path == "/get")
                {
                    Assert.Equal("https://example.test/get?userId=", request.RequestUri.AbsoluteUri);
                    Assert.Equal("user:", request.Headers.GetValues("X-User-Id").Single());
                }
                return Task.FromResult(path switch
                {
                    "/users/1" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"id\":1}", Encoding.UTF8, "application/json")
                    },
                    "/post" => new HttpResponseMessage((HttpStatusCode)statusCode)
                    {
                        Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
                    },
                    "/get" => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                    {
                        Content = new StringContent("{\"error\":\"userId is required\"}", Encoding.UTF8, "application/json")
                    },
                    _ => throw new InvalidOperationException("Unexpected request.")
                });
            });
        var iteration = new HttpIterationDto
        {
            Name = "Capture chain", HttpRequest = null,
            HttpRequests = new()
            {
                new() { Name = "FetchUser", URL = "https://example.test/users/1", HttpMethod = "GET", Capture = new() { To = "UserResponse", As = "Json" } },
                new() { Name = "EchoPost", URL = "https://example.test/post", HttpMethod = "POST", Capture = new() { To = "PostedEcho", As = "Json" } },
                new() {
                    Name = "EchoGet", URL = "https://example.test/get?userId=${PostedEcho.Body.json.userId}", HttpMethod = "GET",
                    HttpHeaders = new() { ["X-User-Id"] = "user:${PostedEcho.Body.json.userId}" }
                }
            }
        };
        var results = await CreateRequestService(handler.Object).SendAsync(iteration, CancellationToken.None);

        Assert.Equal(new[] { "/users/1", "/post", "/get" }, sent);
        Assert.Equal(new int?[] { 200, statusCode, 422 }, results.Select(result => result.StatusCode));
        Assert.Equal(responseBody, results[1].Body);
        Assert.Equal("https://example.test/get?userId=", results[2].Request!.Url);
        Assert.Equal("user:", results[2].Request!.Headers["X-User-Id"].Single());
        Assert.Equal("{\"error\":\"userId is required\"}", results[2].Body);
        Assert.Contains("${PostedEcho.Body.json.userId}", iteration.HttpRequests[2].URL);
        handler.Protected().Verify("SendAsync", Times.Exactly(3), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task ThinkTime_PreviewWaitsForEachPageButExcludesPausesFromHttpLatency()
    {
        var sentAt = new List<double>();
        var elapsed = Stopwatch.StartNew();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((_, _) =>
            {
                sentAt.Add(elapsed.Elapsed.TotalMilliseconds);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
            });
        var results = await CreateRequestService(handler.Object).SendAsync(new HttpIterationDto
        {
            Name = "Think time", HttpRequest = null,
            HttpRequests = new()
            {
                new() { URL = "https://example.test/first", HttpMethod = "GET", ThinkTime = "${Pause}" },
                new() { URL = "https://example.test/second", HttpMethod = "GET", ThinkTime = "400" }
            }
        }, [new() { Name = "Pause", Value = "300", As = "Int" }], CancellationToken.None);

        Assert.Equal(2, sentAt.Count);
        Assert.True(sentAt[0] >= 284);
        Assert.True(sentAt[1] - sentAt[0] >= 384);
        Assert.All(results, result => Assert.True(result.ElapsedMilliseconds < 200, "HTTP latency must exclude think time."));
    }

    [Fact]
    public async Task ThinkTime_SinglePreviewCanBeCancelledBeforeSending()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        var preview = CreateRequestService(handler.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET", ThinkTime = int.MaxValue.ToString()
        }, cancellation.Token);
        Assert.False(preview.IsCompleted);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preview);
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("1e3")]
    [InlineData("2147483648")]
    [InlineData("invalid")]
    public async Task ThinkTime_InvalidValuesAreRejectedBeforeSendingOrSaving(string configured)
    {
        var plan = CreatePlan();
        var request = Assert.IsType<HttpRequestDto>(plan.Rounds[0].Iterations[0].HttpRequest);
        request.ThinkTime = configured;
        var failure = await Assert.ThrowsAsync<ValidationException>(() =>
            new WorkspacePlanService(Options, Metadata).SaveAsync(null, plan, CancellationToken.None));
        Assert.Contains(failure.Errors, error => error.PropertyName.EndsWith(".ThinkTime"));
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        await Assert.ThrowsAsync<ValidationException>(() =>
            CreateRequestService(handler.Object).SendAsync(request, CancellationToken.None));
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("0", 0)]
    [InlineData("125", 125)]
    [InlineData("${Pause}", 250)]
    public void ThinkTime_MappingSetupCopyAndCloningPreserveOptionalOrResolvedSettings(string? configured, int expected)
    {
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string value, string session, CancellationToken token) => value);
        resolver.Setup(service => service.ResolvePlaceholdersAsync<int>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string value, string session, CancellationToken token) => value == "${Pause}" ? 250 : int.Parse(value));
        var request = MapEngineRequest(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET", ThinkTime = configured
        }, resolver.Object);

        Assert.Equal(expected, request.ThinkTime);
        Assert.Equal(expected, Assert.IsType<DomainHttpRequest>(request.Clone()).ThinkTime);
        var command = new DomainHttpRequest.SetupCommand { Url = request.Url, HttpMethod = "GET", ThinkTime = expected };
        var copied = new DomainHttpRequest.SetupCommand();
        command.Copy(copied);
        Assert.Equal(expected, copied.ThinkTime);
        var iteration = new LPS.Domain.HttpIteration(new LPS.Domain.HttpIteration.SetupCommand
        {
            Name = "Think time", Mode = LPS.Domain.Domain.Common.Enums.IterationMode.R, RequestCount = 1
        }, Mock.Of<LPS.Domain.Domain.Common.Interfaces.IExpressionEvaluator>(),
            Mock.Of<LPS.Domain.Common.Interfaces.ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());
        iteration.SetHttpRequests([request], null);
        Assert.Equal(expected, Assert.IsType<LPS.Domain.HttpIteration>(iteration.Clone()).HttpRequests[0].ThinkTime);
    }

    [Fact]
    public void ThinkTime_DomainRejectsNegativeValues()
    {
        var request = new DomainHttpRequest(new DomainHttpRequest.SetupCommand
        {
            Url = new URL("https://example.test"), HttpMethod = "GET", ThinkTime = -1
        }, Mock.Of<LPS.Domain.Common.Interfaces.ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());
        Assert.False(request.IsValid);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    public void CaptureFreshness_MappingAndSequenceSetupPreserveTheConfiguredValue(string? configured, bool expected)
    {
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string value, string session, CancellationToken token) => value);
        resolver.Setup(service => service.ResolvePlaceholdersAsync<bool>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string value, string session, CancellationToken token) => bool.TryParse(value, out var result) && result);
        var request = MapEngineRequest(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET", CaptureEveryResponse = configured!
        }, resolver.Object);
        var iteration = new LPS.Domain.HttpIteration(new LPS.Domain.HttpIteration.SetupCommand
        {
            Name = "Capture freshness", Mode = LPS.Domain.Domain.Common.Enums.IterationMode.R, RequestCount = 1
        }, Mock.Of<LPS.Domain.Domain.Common.Interfaces.IExpressionEvaluator>(),
            Mock.Of<LPS.Domain.Common.Interfaces.ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());
        iteration.SetHttpRequest(request);
        Assert.Equal(expected, iteration.HttpRequest.CaptureEveryResponse);
        iteration.SetHttpRequests([request], null);
        Assert.Equal(expected, iteration.HttpRequests[0].CaptureEveryResponse);
        Assert.Equal(expected, Assert.IsType<DomainHttpRequest>(request.Clone()).CaptureEveryResponse);
        Assert.Equal(expected, Assert.IsType<LPS.Domain.HttpIteration>(iteration.Clone()).HttpRequests[0].CaptureEveryResponse);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderedPages_ConcurrentPreviewsKeepSessionAndGlobalCapturesIsolated(bool global)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var replies = new ConcurrentDictionary<string, string>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
            {
                var user = request.RequestUri!.Segments[1].TrimEnd('/');
                if (request.RequestUri.AbsolutePath.EndsWith("/login"))
                {
                    if (Interlocked.Increment(ref arrived) == 2) ready.SetResult();
                    await ready.Task.WaitAsync(token);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"token\":\"{user}\"}}", Encoding.UTF8, "application/json")
                    };
                }
                replies[user] = request.Headers.GetValues("Authorization").Single();
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        var service = CreateRequestService(handler.Object);
        HttpIterationDto sequence(string user) => new()
        {
            Name = "Sequence", HttpRequest = null, BaseUrl = $"https://example.test/{user}",
            HttpRequests =
            [
                new() { URL = "/login", HttpMethod = "GET", Capture = new() { To = "Login", As = "Json", MakeGlobal = global.ToString() } },
                new() { URL = "/check", HttpMethod = "GET", HttpHeaders = new() { ["Authorization"] = "Bearer ${Login.Body.token}" } }
            ]
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var previews = await Task.WhenAll(service.SendAsync(sequence("first"), timeout.Token), service.SendAsync(sequence("second"), timeout.Token));
        Assert.Equal("Bearer first", replies["first"]);
        Assert.Equal("Bearer second", replies["second"]);
        foreach (var (preview, user) in previews.Zip(new[] { "first", "second" }))
        {
            Assert.Empty(preview[0].ResolvedVariables!);
            Assert.Contains(preview[1].ResolvedVariables!, value =>
                value.Expression == "${Login.Body.token}" && value.Value == user);
            Assert.DoesNotContain(preview[1].ResolvedVariables!, value => value.Value == (user == "first" ? "second" : "first"));
        }
        var isolated = await service.SendAsync(new HttpRequestDto
        {
            URL = "https://example.test/check", HttpMethod = "GET", HttpHeaders = new() { ["Authorization"] = "${Login.Body.token}" }
        }, timeout.Token);
        Assert.Equal(200, isolated.StatusCode);
        Assert.Equal("${Login.Body.token}", replies["check"]);
        Assert.Contains(isolated.ResolvedVariables!, value =>
            value.Expression == "${Login.Body.token}" && value.Value == "${Login.Body.token}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("dEv")]
    public async Task Variables_PreviewsShareDefinitionsAndCapturesButResetCountersBetweenSends(string? environmentName)
    {
        var sent = new List<(string Url, string Authorization, string Counter, string Body)>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
            {
                sent.Add((request.RequestUri!.AbsoluteUri, request.Headers.GetValues("Authorization").Single(),
                    request.Headers.GetValues("X-Counter").Single(),
                    request.Content == null ? "" : await request.Content.ReadAsStringAsync(token)));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"captured\"}", Encoding.UTF8, "application/json")
                };
            });
        var iteration = new HttpIterationDto
        {
            Name = "Variable preview", HttpRequest = null, BaseUrl = "${Base}",
            HttpRequests =
            [
                new()
                {
                    URL = "/first", HttpMethod = "POST", HttpVersion = "1.1",
                    HttpHeaders = new() { ["Authorization"] = "Bearer ${Token}", ["X-Counter"] = "${counter(start=7, name=preview)}" },
                    Payload = new() { Type = 0, Raw = "${Count}" }, Capture = new() { To = "Login", As = "Json" }
                },
                new()
                {
                    URL = "${Next}", HttpMethod = "GET", HttpVersion = "1.1",
                    HttpHeaders = new() { ["Authorization"] = "${Token}-${Login.Body.token}", ["X-Counter"] = "${counter(start=7, name=preview)}" }
                }
            ]
        };
        VariableDto[] variables =
        [
            new() { Name = "Base", Value = "https://example.test/api" },
            new() { Name = "Token", Value = "shared" },
            new() { Name = "Count", Value = "12", As = "Int" },
            new() { Name = "Next", Value = "https://other.test/next" },
            new() { Name = "Unused", Value = "not looked up" }
        ];
        EnvironmentDto[] environments =
        [
            new() { Name = "Dev", Variables =
            [
                new() { Name = "Base", Value = "https://dev.test/api" },
                new() { Name = "Token", Value = "dev-token" },
                new() { Name = "Count", Value = "24", As = "Int" }
            ] }
        ];
        var preview = new WorkspaceRequestPreview(iteration, variables, environments, environmentName);
        var original = JsonSerializer.Serialize(preview);
        var service = CreateRequestService(handler.Object);

        var first = await service.SendAsync(preview, CancellationToken.None);
        var snapshots = JsonSerializer.Serialize(first.Select(result => result.ResolvedVariables));
        var second = await service.SendAsync(preview, CancellationToken.None);

        var tokenValue = environmentName == null ? "shared" : "dev-token";
        foreach (var results in new[] { first, second })
        {
            Assert.NotNull(results[0].ResolvedVariables);
            Assert.NotNull(results[1].ResolvedVariables);
            Assert.Contains(results[0].ResolvedVariables, value => value.Expression == "${Token}" && value.Value == tokenValue);
            Assert.Contains(results[0].ResolvedVariables, value =>
                value.Expression == "${Count}" && value.Value == (environmentName == null ? "12" : "24"));
            Assert.Contains(results[1].ResolvedVariables, value => value.Expression == "${Login.Body.token}" && value.Value == "captured");
            Assert.DoesNotContain(results[0].ResolvedVariables, value => value.Expression == "${Login.Body.token}");
            Assert.DoesNotContain(results[1].ResolvedVariables, value => value.Expression == "${Count}");
            Assert.DoesNotContain(results.SelectMany(result => result.ResolvedVariables!), value => value.Expression == "${Unused}");
            Assert.Equal(new[] { "7", "8" }, results.SelectMany(result => result.ResolvedVariables!)
                .Where(value => value.Expression == "${counter(start=7, name=preview)}").Select(value => value.Value));
        }
        Assert.Equal(snapshots, JsonSerializer.Serialize(first.Select(result => result.ResolvedVariables)));
        Assert.Equal(new[] { environmentName == null ? "https://example.test/api/first" : "https://dev.test/api/first",
            "https://other.test/next" }, sent.Take(2).Select(item => item.Url));
        Assert.Equal(new[] { $"Bearer {tokenValue}", $"{tokenValue}-captured" }, sent.Take(2).Select(item => item.Authorization));
        Assert.Equal(new[] { "7", "8", "7", "8" }, sent.Select(item => item.Counter));
        Assert.Equal(environmentName == null ? "12" : "24", sent[0].Body);
        Assert.Equal(original, JsonSerializer.Serialize(preview));
    }

    [Theory]
    [InlineData(1, 4095, false)]
    [InlineData(1, 4097, true)]
    [InlineData(201, 1, true)]
    [InlineData(20, 4096, true)]
    public async Task Variables_ResolvedPreviewsAreBoundedWithoutChangingRequestsOrTheNextPage(
        int lookups, int length, bool truncated)
    {
        var value = length == 4097 ? new string('x', 4095) + "\U0001F600" : new string('x', length);
        var bodies = new List<string>();
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
            {
                bodies.Add(await request.Content!.ReadAsStringAsync(token));
                return new(HttpStatusCode.OK);
            });
        var results = await CreateRequestService(handler.Object).SendAsync(new HttpIterationDto
        {
            Name = "Bounded resolutions", HttpRequest = null,
            HttpRequests =
            [
                new() { URL = "https://example.test/first", HttpMethod = "POST",
                    Payload = new() { Type = 0, Raw = string.Concat(Enumerable.Repeat("${Value}", lookups)) } },
                new() { URL = "https://example.test/next", HttpMethod = "POST",
                    Payload = new() { Type = 0, Raw = "${Tail}" } }
            ]
        }, [new() { Name = "Value", Value = value }, new() { Name = "Tail", Value = "done" }], CancellationToken.None);

        Assert.Equal(string.Concat(Enumerable.Repeat(value, lookups)), bodies[0]);
        Assert.Equal("done", bodies[1]);
        Assert.NotNull(results[0].ResolvedVariables);
        Assert.Equal(lookups == 201 ? 200 : lookups == 20 ? 16 : 1, results[0].ResolvedVariables.Count);
        Assert.Equal("${Value}", results[0].ResolvedVariables[0].Expression);
        Assert.Equal(value[..Math.Min(value.Length, length == 4097 ? 4095 : 4096)], results[0].ResolvedVariables[0].Value);
        Assert.Equal(length > 4096, results[0].ResolvedVariables[0].Truncated);
        Assert.All(results[0].ResolvedVariables, item =>
        {
            Assert.InRange(item.Expression.Length, 0, 4096);
            Assert.InRange(item.Value.Length, 0, 4096);
            Assert.False(item.Value.Length > 0 && char.IsHighSurrogate(item.Value[^1]));
        });
        Assert.InRange(results[0].ResolvedVariables.Sum(item => item.Expression.Length + item.Value.Length), 1, 65536);
        if (lookups == 20)
            Assert.Equal(65536, results[0].ResolvedVariables.Sum(item => item.Expression.Length + item.Value.Length));
        Assert.Equal(truncated, results[0].ResolvedVariablesTruncated);
        Assert.Contains(results[1].ResolvedVariables!, item => item.Expression == "${Tail}" && item.Value == "done" && !item.Truncated);
        Assert.False(results[1].ResolvedVariablesTruncated);
    }

    [Fact]
    public async Task Variables_LongExpressionsAreShortenedWithoutChangingTheirEvaluation()
    {
        var placeholder = "Unknown(" + new string('x', 5000) + ")";
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
            {
                Assert.Equal("", await request.Content!.ReadAsStringAsync(token));
                return new(HttpStatusCode.OK);
            });
        var result = await CreateRequestService(handler.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "POST",
            Payload = new() { Type = 0, Raw = "${" + placeholder + "}" }
        }, CancellationToken.None);
        var resolution = Assert.Single(result.ResolvedVariables!);
        Assert.Equal("${" + placeholder[..4093] + "}", resolution.Expression);
        Assert.Equal("", resolution.Value);
        Assert.True(resolution.Truncated);
        Assert.True(result.ResolvedVariablesTruncated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Variables_FailedOrCancelledPreviewsDoNotLeakResolutionsIntoTheNextSend(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((_, token) =>
            {
                if (++attempts == 1)
                {
                    if (cancel)
                    {
                        cancellation.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                    throw new HttpRequestException("Synthetic failure");
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });
        var service = CreateRequestService(handler.Object);
        var request = new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "GET",
            HttpHeaders = new() { ["X-Counter"] = "${counter(start=7, name=preview)}" }
        };
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SendAsync(request, cancellation.Token));
        else
            await Assert.ThrowsAsync<HttpRequestException>(() => service.SendAsync(request, cancellation.Token));
        var next = await service.SendAsync(request, CancellationToken.None);
        var resolution = Assert.Single(next.ResolvedVariables!);
        Assert.Equal("${counter(start=7, name=preview)}", resolution.Expression);
        Assert.Equal("7", resolution.Value);
    }

    [Fact]
    public async Task Variables_SkippedPagesReturnOnlyTheirOwnResolvedConditions()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK));
        var results = await CreateRequestService(handler.Object).SendAsync(new HttpIterationDto
        {
            Name = "Skip resolutions", HttpRequest = null,
            HttpRequests =
            [
                new() { URL = "https://example.test/skipped", HttpMethod = "GET", SkipIf = "${Skip}" },
                new() { URL = "https://example.test/sent", HttpMethod = "GET" }
            ]
        }, [new() { Name = "Skip", Value = "true", As = "Boolean" }], CancellationToken.None);
        Assert.True(results[0].Skipped);
        Assert.Contains(results[0].ResolvedVariables!, value => value.Expression == "${Skip}" && value.Value.Equals("true", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(results[1].ResolvedVariables!);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Missing")]
    public async Task Environments_UnknownSelectionsFailBeforePreviewOrRun(string name)
    {
        var plans = new WorkspacePlanService(Options, Metadata);
        var saved = await plans.SaveAsync(null, CreatePlan(), CancellationToken.None);
        var runs = new WorkspaceRunService(plans, Options, NullLogger<WorkspaceRunService>.Instance, Metadata);
        var runFailure = await Assert.ThrowsAsync<ValidationException>(() =>
            runs.StartAsync(saved.Id, CancellationToken.None, environmentName: name));
        Assert.Contains(runFailure.Errors, failure => failure.PropertyName == "EnvironmentName");
        Assert.Empty((await runs.ListAsync(CancellationToken.None)).Items);
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var previewFailure = await Assert.ThrowsAsync<ValidationException>(() => CreateRequestService(handler.Object).SendAsync(
            new WorkspaceRequestPreview(new HttpIterationDto(), EnvironmentName: name), CancellationToken.None));
        Assert.Contains(previewFailure.Errors, failure => failure.PropertyName == "EnvironmentName");
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("bad-name", "String", "literal", "Name")]
    [InlineData("Count", "UnknownType", "literal", "As")]
    [InlineData("Count", "Int", "not a number", "Value")]
    public async Task Environments_PreviewErrorsAddressTheEnvironmentVariable(string name, string type, string value, string field)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var preview = new WorkspaceRequestPreview(new HttpIterationDto
        {
            Name = "Preview", HttpRequest = null,
            HttpRequests = [new() { URL = "https://example.test", HttpMethod = "GET" }]
        }, Environments: [new() { Name = "Dev", Variables = [new() { Name = name, As = type, Value = value }] }],
            EnvironmentName: "Dev");
        var failure = await Assert.ThrowsAsync<ValidationException>(() =>
            CreateRequestService(handler.Object).SendAsync(preview, CancellationToken.None));
        Assert.Contains(failure.Errors, error => error.PropertyName == $"Environments[0].Variables[0].{field}");
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Environments_DuplicateNamesFailApplicationValidationForSavingAndPreview()
    {
        var plan = CreatePlan();
        plan.Environments = [new() { Name = "Dev" }, new() { Name = "dev" }];
        var failure = await Assert.ThrowsAsync<ValidationException>(() =>
            new WorkspacePlanService(Options, Metadata).SaveAsync(null, plan, CancellationToken.None));
        Assert.Contains(failure.Errors, error => error.PropertyName == "Environments");
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        failure = await Assert.ThrowsAsync<ValidationException>(() => CreateRequestService(handler.Object).SendAsync(
            new WorkspaceRequestPreview(new HttpIterationDto(), Environments: plan.Environments.ToArray()), CancellationToken.None));
        Assert.Contains(failure.Errors, error => error.PropertyName == "Environments");
    }

    [Theory]
    [InlineData("bad-name", "String", "value", "Name")]
    [InlineData(null, "String", "value", "Name")]
    [InlineData("Metrics", "String", "value", "Name")]
    [InlineData("Value", "UnknownType", "value", "As")]
    [InlineData("Value", "Int", "not a number", "Value")]
    [InlineData("Value", "Boolean", "not a boolean", "Value")]
    public async Task Variables_PreviewReusesValidationAndDoesNotSendInvalidDefinitions(
        string? name, string type, string value, string field)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var iteration = new HttpIterationDto
        {
            Name = "Preview", HttpRequest = null,
            HttpRequests = [new() { URL = "https://example.test", HttpMethod = "GET" }]
        };

        var error = await Assert.ThrowsAsync<ValidationException>(() => CreateRequestService(handler.Object)
            .SendAsync(iteration, [new() { Name = name!, Value = value, As = type }], CancellationToken.None));

        Assert.Contains(error.Errors, failure => failure.PropertyName == $"Variables[0].{field}");
        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("${Missing}", "${Missing}")]
    [InlineData("${unknownMethod()}", "")]
    [InlineData("${base64decode(value=not-base64)}", "")]
    public async Task Variables_PreviewSendsWithRuntimePlaceholderFallback(string binding, string expected)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (request, token) =>
            {
                Assert.Equal($"value:{expected}", request.Headers.GetValues("X-Value").Single());
                Assert.Equal(expected, await request.Content!.ReadAsStringAsync(token));
                return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("invalid value") };
            });
        var result = await CreateRequestService(handler.Object).SendAsync(new HttpRequestDto
        {
            URL = "https://example.test", HttpMethod = "POST",
            HttpHeaders = new() { ["X-Value"] = $"value:{binding}" },
            Payload = new() { Type = Payload.PayloadType.Raw, Raw = binding }
        }, CancellationToken.None);
        Assert.Equal(422, result.StatusCode);
        Assert.Equal("invalid value", result.Body);
        Assert.Equal($"value:{expected}", result.Request!.Headers["X-Value"].Single());
        Assert.Equal(expected, result.Request.Body);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Variables_PreviewPreservesUnresolvedStringDefinitionsLikeRuntime(bool environment)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                Assert.Equal("${Missing}", request.Headers.GetValues("X-Value").Single());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });
        var definition = new VariableDto { Name = "Value", As = "String", Value = "${Missing}" };
        var preview = new WorkspaceRequestPreview(new HttpIterationDto
        {
            Name = "Preview", HttpRequest = null,
            HttpRequests = [new() { URL = "https://example.test", HttpMethod = "GET", HttpHeaders = new() { ["X-Value"] = "${Value}" } }]
        }, Variables: environment ? [] : [definition],
            Environments: environment ? [new() { Name = "Dev", Variables = [definition] }] : [],
            EnvironmentName: environment ? "Dev" : null);

        var result = Assert.Single(await CreateRequestService(handler.Object).SendAsync(preview, CancellationToken.None));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("${Missing}", result.Request!.Headers["X-Value"].Single());
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Fact]
    public async Task Variables_PreviewDoesNotBlockUnresolvedCircularStringDefinitions()
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                Assert.Equal("${B}", request.Headers.GetValues("X-Value").Single());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            });
        var results = await CreateRequestService(handler.Object).SendAsync(new HttpIterationDto
        {
            Name = "Preview", HttpRequest = null,
            HttpRequests = [new() { URL = "https://example.test", HttpMethod = "GET", HttpHeaders = new() { ["X-Value"] = "${A}" } }]
        }, [new() { Name = "A", Value = "${B}" }, new() { Name = "B", Value = "${A}" }], CancellationToken.None);
        Assert.Equal(200, Assert.Single(results).StatusCode);
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    private static PlanDto CreatePlan() => new()
    {
        Name = "Workspace test",
        Rounds = new List<RoundDto>
        {
            new()
            {
                Name = "Round 1", NumberOfClients = "2", RunClientsSequentially = "true",
                Iterations = new List<HttpIterationDto>
                {
                    new()
                    {
                        Name = "Request 1", Mode = "R", RequestCount = "1",
                        HttpRequest = new HttpRequestDto { URL = "http://127.0.0.1:8098/test", HttpMethod = "GET" }
                    }
                }
            }
        }
    };

    public void Dispose()
    {
        _metadata?.Dispose();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}