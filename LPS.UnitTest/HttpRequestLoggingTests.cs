using System.Net;
using System.Text;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Interfaces;
using LPS.Domain.LPSRun.IterationMode;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.Monitoring.Hosts;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using Moq;

namespace LPS.UnitTest;

public class HttpRequestLoggingTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ResolvedRequest_LogsBoundedSerializedBodyOnlyWhenEnabled(bool logBody, bool verbose)
    {
        var logs = new List<string>();
        var logger = CreateLogger(logs, verbose);
        var raw = new string('x', 16 * 1024) + "must-not-appear-in-preview";
        var content = new SingleSerializationContent(Encoding.UTF8.GetBytes(raw), "application/json");
        using var transport = new HttpClient(new RecordingHandler(async (message, token) =>
        {
            if (!logBody || !verbose) Assert.Same(content, message.Content);
            using var received = new MemoryStream();
            await message.Content!.CopyToAsync(received, token);
            Assert.Equal(Encoding.UTF8.GetBytes(raw), received.ToArray());
        }));
        var message = new HttpRequestMessage(HttpMethod.Post, "https://echo.example/post?userId=1") { Content = content };
        message.Headers.Add("X-User-Id", "1");
        message.Headers.Add("Authorization", "Bearer private-header-value");
        var builder = new Mock<IMessageService>();
        builder.Setup(value => value.BuildAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((message, 0L));
        using var client = CreateClient(logger, transport, builder.Object, logBody);
        var request = new HttpRequest(new HttpRequest.SetupCommand
        {
            Name = "EchoPost", Url = new URL("https://template.example/post"), HttpMethod = "POST"
        }, logger, Mock.Of<IRuntimeOperationIdProvider>());

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request, 2)).StatusCode);
        Assert.Equal(1, content.Serializations);
        var details = logs.Where(log => log.Contains("Resolved request details")).ToArray();
        if (!verbose) Assert.Empty(details);
        else
        {
            var log = Assert.Single(details);
            Assert.Contains("Request: 'EchoPost' - Attempt: 2", log);
            Assert.Contains("URL: https://echo.example/post?userId=1", log);
            Assert.Contains("X-User-Id: 1", log);
            Assert.Contains("Authorization: [redacted]", log);
            Assert.DoesNotContain("private-header-value", log);
            Assert.DoesNotContain("template.example", log);
            Assert.DoesNotContain("${UserResponse", log);
            if (logBody)
            {
                Assert.Contains("16384 bytes captured (truncated)", log);
                Assert.Contains(new string('x', 16 * 1024), log);
                Assert.DoesNotContain("must-not-appear-in-preview", log);
            }
            else Assert.Contains("Request Body: (not logged;", log);
        }
        Assert.Contains(logs, log => log.Contains("Attempt: 2 - Response received") && log.Contains("\n\tStatus Code: 200"));
    }

    [Fact]
    public async Task BinaryRequest_LogsExactBase64WithoutASecondSerialization()
    {
        var logs = new List<string>();
        var logger = CreateLogger(logs);
        byte[] bytes = [0, 255, 128, 13, 10];
        var content = new SingleSerializationContent(bytes, "application/octet-stream");
        using var transport = new HttpClient(new RecordingHandler(async (message, token) =>
        {
            using var received = new MemoryStream();
            await message.Content!.CopyToAsync(received, token);
            Assert.Equal(bytes, received.ToArray());
        }));
        var builder = new Mock<IMessageService>();
        builder.Setup(value => value.BuildAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new HttpRequestMessage(HttpMethod.Post, "https://echo.example/upload") { Content = content }, 0L));
        using var client = CreateClient(logger, transport, builder.Object, true);
        var request = new HttpRequest(new HttpRequest.SetupCommand
        {
            Name = "Upload", Url = new URL("https://echo.example/upload"), HttpMethod = "POST"
        }, logger, Mock.Of<IRuntimeOperationIdProvider>());
        await client.SendAsync(request);
        Assert.Equal(1, content.Serializations);
        var log = Assert.Single(logs, value => value.Contains("Resolved request details"));
        Assert.Contains("Request Body (Base64): 5 serialized bytes; 5 bytes captured", log);
        Assert.Contains(Convert.ToBase64String(bytes), log);
    }

    [Fact]
    public async Task TransportReplay_LogsTheInitialRequestWithoutDuplicatingItsBody()
    {
        var logs = new List<string>();
        var logger = CreateLogger(logs);
        const string body = "{\"userId\":1}";
        using var transport = new HttpClient(new RecordingHandler(async (message, token) =>
        {
            for (var replay = 0; replay < 2; replay++)
            {
                using var received = new MemoryStream();
                await message.Content!.CopyToAsync(received, token);
                Assert.Equal(Encoding.UTF8.GetBytes(body), received.ToArray());
            }
            message.RequestUri = new Uri("https://echo.example/redirected");
            message.Method = HttpMethod.Get;
            message.Headers.Remove("X-User-Id");
            message.Content = null;
        }));
        var message = new HttpRequestMessage(HttpMethod.Post, "https://echo.example/post")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        message.Headers.Add("X-User-Id", "1");
        var builder = new Mock<IMessageService>();
        builder.Setup(value => value.BuildAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((message, 0L));
        using var client = CreateClient(logger, transport, builder.Object, true);
        var request = new HttpRequest(new HttpRequest.SetupCommand
        {
            Name = "Replay", Url = new URL("https://echo.example/post"), HttpMethod = "POST"
        }, logger, Mock.Of<IRuntimeOperationIdProvider>());

        await client.SendAsync(request);

        var log = Assert.Single(logs, value => value.Contains("Resolved request details"));
        Assert.Contains("Method: POST", log);
        Assert.Contains("URL: https://echo.example/post", log);
        Assert.Contains("X-User-Id: 1", log);
        Assert.Contains("12 serialized bytes; 12 bytes captured", log);
        Assert.DoesNotContain("redirected", log);
        Assert.DoesNotContain(body + body, log);
    }

    [Fact]
    public async Task TransportFailure_LogsResolvedDetailsAndPreservesTheException()
    {
        var logs = new List<string>();
        var logger = CreateLogger(logs);
        var failure = new HttpRequestException("test transport failure");
        using var transport = new HttpClient(new RecordingHandler((_, _) => throw failure));
        var builder = new Mock<IMessageService>();
        builder.Setup(value => value.BuildAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new HttpRequestMessage(HttpMethod.Get, "https://echo.example/failure"), 0L));
        using var client = CreateClient(logger, transport, builder.Object, false);
        var request = new HttpRequest(new HttpRequest.SetupCommand
        {
            Name = "Failure", Url = new URL("https://echo.example/failure"), HttpMethod = "GET"
        }, logger, Mock.Of<IRuntimeOperationIdProvider>());

        Assert.Same(failure, await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, 2)));
        var log = Assert.Single(logs, value => value.Contains("Resolved request details"));
        Assert.Contains("Request: 'Failure' - Attempt: 2", log);
        Assert.Contains(logs, value => value.Contains("test transport failure"));
        Assert.DoesNotContain(logs, value => value.Contains("Response received"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderedRequests_KeepExpressionsSkipsAndRetriesInOrderWithCorrelatedAttemptLogs(bool skipIteration)
    {
        var logs = new List<string>();
        var timeline = new List<string>();
        var logger = CreateLogger(logs);
        var operation = Mock.Of<IRuntimeOperationIdProvider>();
        var expressions = new Mock<IExpressionEvaluator>();
        expressions.Setup(value => value.EvaluateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string condition, string _, CancellationToken _) => condition is "skip" or "true");
        expressions.Setup(value => value.RunAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((hook, _, _) => timeline.Add(hook))
            .Returns(Task.CompletedTask);
        var requests = new[]
        {
            new HttpRequest(new HttpRequest.SetupCommand { Name = "Skipped", Url = new URL("https://echo.example/skipped"), HttpMethod = "GET", HttpVersion = "1.1", SkipIf = "skip" }, logger, operation),
            new HttpRequest(new HttpRequest.SetupCommand {
                Name = "First", Url = new URL("https://echo.example/first"), HttpMethod = "GET", HttpVersion = "1.1",
                Before = ["first-before"], After = ["first-after"],
                Retry = new RetryPolicy { MaxRetries = 1, DelayInMs = 1 }
            }, logger, operation),
            new HttpRequest(new HttpRequest.SetupCommand {
                Name = "Second", Url = new URL("https://echo.example/second"), HttpMethod = "GET", HttpVersion = "1.1",
                Before = ["second-before"], After = ["second-after"]
            }, logger, operation)
        };
        var builder = new Mock<IMessageService>();
        builder.Setup(value => value.BuildAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpRequest request, string _, CancellationToken _) =>
                (new HttpRequestMessage(new HttpMethod(request.HttpMethod), request.Url.Url), 0L));
        using var transport = new HttpClient(new RecordingHandler((message, _) =>
        {
            timeline.Add(message.RequestUri!.AbsolutePath);
            return Task.CompletedTask;
        }));
        using var client = CreateClient(logger, transport, builder.Object, false);
        var skipped = new Mock<ISkippedRequestReporter>();
        var iteration = new HttpIteration(new HttpIteration.SetupCommand
        {
            Name = "Sequence", Mode = LPS.Domain.Domain.Common.Enums.IterationMode.R, RequestCount = 1,
            Before = ["iteration-before"], After = ["iteration-after"], SkipIf = skipIteration ? "skip" : null
        }, expressions.Object, logger, operation);
        iteration.SetHttpRequests(requests, "https://echo.example");
        var command = new HttpIteration.ExecuteCommand(client, logger, Mock.Of<IWatchdog>(), operation,
            skipped.Object, Mock.Of<IMetricsDataMonitor>(), Mock.Of<IIterationStatusMonitor>());
        await command.ExecuteAsync(iteration, CancellationToken.None);
        if (skipIteration)
        {
            Assert.Equal(LPS.Domain.Domain.Common.Enums.CommandExecutionStatus.Skipped, command.Status);
            Assert.Equal(new[] { "iteration-before" }, timeline);
            return;
        }
        Assert.Equal(LPS.Domain.Domain.Common.Enums.CommandExecutionStatus.Completed, command.Status);
        Assert.Equal(new[] { "iteration-before", "first-before", "/first", "/first", "first-after", "second-before", "/second", "second-after", "iteration-after" }, timeline);
        var details = logs.Where(log => log.Contains("Resolved request details")).ToArray();
        Assert.Equal(3, details.Length);
        Assert.Contains("Request: 'First' - Attempt: 1", details[0]);
        Assert.Contains("Request: 'First' - Attempt: 2", details[1]);
        Assert.Contains("Request: 'Second' - Attempt: 1", details[2]);
        Assert.Contains(logs, log => log.Contains("Request: 'Skipped'") && log.Contains("No request sent."));
        Assert.DoesNotContain(details, log => log.Contains("'Skipped'"));
        skipped.Verify(value => value.ReportSkippedRequestAsync(requests[0].Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static LPS.Domain.Common.Interfaces.ILogger CreateLogger(List<string> logs, bool verbose = true)
    {
        var logger = new Mock<LPS.Domain.Common.Interfaces.ILogger>();
        logger.Setup(value => value.IsEnabled(LPSLoggingLevel.Verbose)).Returns(verbose);
        logger.Setup(value => value.LogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<LPSLoggingLevel>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, LPSLoggingLevel, CancellationToken>((_, message, _, _) => logs.Add(message))
            .Returns(Task.CompletedTask);
        return logger.Object;
    }

    private static HttpClientService CreateClient(LPS.Domain.Common.Interfaces.ILogger logger, HttpClient transport,
        IMessageService builder, bool logBody)
    {
        var config = new HttpClientConfiguration(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 10,
            TimeSpan.FromSeconds(10), HeaderValidationMode.RawPassthrough, logRequestBody: logBody);
        var processing = new Mock<IResponseProcessingService>();
        processing.Setup(value => value.ProcessResponseAsync(It.IsAny<HttpResponseMessage>(), It.IsAny<HttpRequest>(),
                It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<HostKey>(), It.IsAny<CancellationToken>(), It.IsAny<BoundedBodyBuffer>()))
            .ReturnsAsync((HttpResponseMessage response, HttpRequest request, bool _, string _, HostKey _, CancellationToken _, BoundedBodyBuffer _) =>
                (new HttpResponse.SetupCommand {
                    HttpRequestId = request.Id, StatusCode = response.StatusCode,
                    StatusMessage = response.ReasonPhrase, IsSuccessStatusCode = response.IsSuccessStatusCode,
                    LocationToResponse = string.Empty
                }, 0d, TimeSpan.Zero));
        return new HttpClientService(config, logger, Mock.Of<IRuntimeOperationIdProvider>(),
            Mock.Of<ICacheService<string>>(), Mock.Of<ICacheService<IHttpResponseVariableHolder>>(),
            Mock.Of<ISessionManager>(), builder, null, null, processing.Object, Mock.Of<IVariableManager>(),
            Mock.Of<IPlaceholderResolverService>(), transport);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task> inspect) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await inspect(request, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK") };
        }
    }

    private sealed class SingleSerializationContent : HttpContent
    {
        private readonly byte[] _bytes;
        public int Serializations { get; private set; }
        public SingleSerializationContent(byte[] bytes, string mediaType)
        {
            _bytes = bytes;
            Headers.ContentType = new(mediaType);
        }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Assert.Equal(1, ++Serializations);
            await stream.WriteAsync(_bytes);
        }
        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }
    }
}
