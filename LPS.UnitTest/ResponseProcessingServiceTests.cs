using System.Net;
using System.Text;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Domain.LPSFlow.LPSHandlers;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients.CachService;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SampleResponseServices;
using LPS.Infrastructure.LPSClients.URLServices;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.PlaceHolderService;
using LPS.Infrastructure.PlaceHolderService.Methods;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using LPS.Infrastructure.Monitoring.Hosts;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Xunit;

namespace LPS.UnitTest
{
    public class ResponseProcessingServiceTests
    {
        [Fact]
        public async Task WithoutCapture_StreamsTheWholeLoadResponseWithoutCachingItsBody()
        {
            var logger = Mock.Of<ILogger>();
            var operation = Mock.Of<IRuntimeOperationIdProvider>();
            var request = new HttpRequest(new HttpRequest.SetupCommand
            {
                Url = new URL("https://example.test"), HttpMethod = "GET"
            }, logger, operation);
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var cache = new MemoryCacheService<string>(memory);
            double received = 0;
            var metrics = new Mock<IMetricsService>();
            metrics.Setup(value => value.TryUpdateDataReceivedAsync(request.Id, It.IsAny<double>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, double, CancellationToken>((_, bytes, _) => received += bytes)
                .Returns(new ValueTask<bool>(true));
            var service = new ResponseProcessingService(cache, logger, operation, Mock.Of<IResponsePersistenceFactory>(),
                metrics.Object, new UrlSanitizationService(), Mock.Of<IHostMetricsService>());
            using var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new string('x', 150_000))
            };
            var result = await service.ProcessResponseAsync(response, request, false, "session",
                HostKey.From(new Uri("https://example.test")), CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, result.command.StatusCode);
            Assert.True(request.CaptureEveryResponse);
            Assert.Equal(150_000, received);
            Assert.Null(await cache.GetItemAsync($"{CachePrefixes.Content}{request.Id}-session"));
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData(false, false)]
        [InlineData(null, true)]
        [InlineData(false, true)]
        public async Task Preview_ReturnsCurrentBodyIndependentlyOfCaptureCaching(bool? freshness, bool global)
        {
            using var fixture = new PreviewFixture(
                CreateJsonResponse("{\"value\":\"first\"}"), CreateJsonResponse("{\"value\":\"second\"}"));
            var request = fixture.CreateRequest(freshness, global);
            await fixture.Client.SendPreviewAsync(request, 1024);
            Assert.Equal("first", await fixture.CapturedValueAsync());
            var current = await fixture.Client.SendPreviewAsync(request, 1024);

            Assert.Equal("{\"value\":\"second\"}", Encoding.UTF8.GetString(current.Body));
            Assert.Equal(freshness == false ? "first" : "second", await fixture.CapturedValueAsync());
            Assert.Contains("application/json", await fixture.Resolver.ResolvePlaceholdersAsync<string>(
                "${Saved.Headers.Content-Type}", fixture.Client.SessionId, CancellationToken.None));
            fixture.Metrics.VerifyNoOtherCalls();
            fixture.HostMetrics.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(63, false)]
        [InlineData(64, false)]
        [InlineData(65, true)]
        public async Task Preview_BoundsOnlyTheDisplayBufferAndKeepsCompleteCaptures(int length, bool truncated)
        {
            var json = "{\"value\":\"" + new string('x', length) + "\"}";
            using var fixture = new PreviewFixture(CreateJsonResponse(json));
            var result = await fixture.Client.SendPreviewAsync(fixture.CreateRequest(null, false), 64);
            Assert.Equal(64, result.Body.Length);
            Assert.True(result.Truncated);
            Assert.Equal(new string('x', length), await fixture.CapturedValueAsync());

            using var uncaptured = new PreviewFixture(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new string('x', length))
            });
            var request = uncaptured.CreateRequest(null, false, capture: false);
            var preview = await uncaptured.Client.SendPreviewAsync(request, 64);
            Assert.Equal(Math.Min(length, 64), preview.Body.Length);
            Assert.Equal(truncated, preview.Truncated);
            Assert.Null(await uncaptured.Cache.GetItemAsync($"{CachePrefixes.Content}{request.Id}-{uncaptured.Client.SessionId}"));
        }

        [Fact]
        public async Task Preview_PropagatesBodyReadFailures()
        {
            var stream = new Mock<Stream>();
            stream.SetupGet(value => value.CanRead).Returns(true);
            stream.Setup(value => value.ReadAsync(It.IsAny<Memory<byte>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("response stream failed"));
            using var fixture = new PreviewFixture(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream.Object)
            });
            var failure = await Assert.ThrowsAsync<IOException>(() =>
                fixture.Client.SendPreviewAsync(fixture.CreateRequest(null, false), 64));
            Assert.Equal("response stream failed", failure.Message);
            fixture.Metrics.VerifyNoOtherCalls();
            fixture.HostMetrics.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(false, HttpStatusCode.OK)]
        [InlineData(true, HttpStatusCode.OK)]
        [InlineData(true, HttpStatusCode.NoContent)]
        public async Task ProcessResponseAsync_IsolatesSessionsAndRefreshesOrderedCaptures(bool sequence, HttpStatusCode secondStatus)
        {
            var requestId = Guid.NewGuid();
            var logger = new Mock<ILogger>();
            var operationIdProvider = new Mock<IRuntimeOperationIdProvider>();
            operationIdProvider.SetupGet(provider => provider.OperationId).Returns("test");

            var request = new HttpRequest(new HttpRequest.SetupCommand
            {
                Id = requestId,
                Url = new URL("https://example.com/api/carts"),
                HttpMethod = "POST",
                IsValid = true
            }, logger.Object, operationIdProvider.Object);
            if (sequence)
            {
                var iteration = new HttpIteration(new HttpIteration.SetupCommand
                {
                    Name = "Sequence", Mode = LPS.Domain.Domain.Common.Enums.IterationMode.R, RequestCount = 1
                }, Mock.Of<LPS.Domain.Domain.Common.Interfaces.IExpressionEvaluator>(), logger.Object, operationIdProvider.Object);
                iteration.SetHttpRequests(new[] { request }, "https://example.com");
            }

            using var memoryCache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 });
            var cache = new MemoryCacheService<string>(memoryCache);
            var metricsService = new Mock<IMetricsService>();
            metricsService
                .Setup(service => service.TryUpdateDataReceivedAsync(requestId, It.IsAny<double>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            var hostMetricsService = new Mock<IHostMetricsService>();
            hostMetricsService
                .Setup(service => service.UpdateDataReceivedAsync(It.IsAny<HostKey>(), It.IsAny<double>(), It.IsAny<CancellationToken>()))
                .Returns(ValueTask.CompletedTask);
            var service = new ResponseProcessingService(
                cache,
                logger.Object,
                operationIdProvider.Object,
                Mock.Of<IResponsePersistenceFactory>(),
                metricsService.Object,
                Mock.Of<IUrlSanitizationService>(),
                hostMetricsService.Object);
            var hostKey = HostKey.From(new Uri("https://example.com/api/carts"));

            using var firstResponse = CreateJsonResponse("{\"id\":\"cart-1\"}");
            using var secondResponse = CreateJsonResponse("{\"id\":\"cart-2\"}");
            secondResponse.StatusCode = secondStatus;

            var firstResult = await service.ProcessResponseAsync(firstResponse, request, true, "session-1", hostKey, CancellationToken.None);
            var firstContent = await cache.GetItemAsync($"{CachePrefixes.Content}{request.Id}-session-1");
            var secondSession = sequence ? "session-1" : "session-2";
            var secondResult = await service.ProcessResponseAsync(secondResponse, request, true, secondSession, hostKey, CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, firstResult.command.StatusCode);
            Assert.Equal(secondStatus, secondResult.command.StatusCode);

            var secondContent = await cache.GetItemAsync($"{CachePrefixes.Content}{request.Id}-{secondSession}");

            Assert.Equal("{\"id\":\"cart-1\"}", firstContent);
            Assert.Equal(secondStatus == HttpStatusCode.NoContent ? "" : "{\"id\":\"cart-2\"}", secondContent);
        }

        private static HttpResponseMessage CreateJsonResponse(string content)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        }

        private sealed class PreviewFixture : IDisposable
        {
            private readonly MemoryCache _memory = new(new MemoryCacheOptions());
            private readonly ILogger _logger = Mock.Of<ILogger>();
            private readonly IRuntimeOperationIdProvider _operation = Mock.Of<IRuntimeOperationIdProvider>();
            private readonly HttpClient _transport;
            public Mock<IMetricsService> Metrics { get; } = new(MockBehavior.Strict);
            public Mock<IHostMetricsService> HostMetrics { get; } = new(MockBehavior.Strict);
            public MemoryCacheService<string> Cache { get; }
            public HttpClientService Client { get; }
            public IPlaceholderResolverService Resolver { get; }

            public PreviewFixture(params HttpResponseMessage[] responses)
            {
                Cache = new(_memory);
                var sessions = new SessionManager(_operation, _logger);
                var variables = new VariableManager(_operation, _logger);
                Resolver = new PlaceholderResolverService(
                    new PlaceholderProcessor(Array.Empty<IPlaceholderMethod>(), sessions, variables, _operation, _logger),
                    _operation, _logger);
                var configuration = HttpClientConfiguration.GetDefaultInstance();
                var messages = new MessageService(new HttpHeadersService(configuration, Resolver), _logger, _operation,
                    new MemoryCacheService<long>(_memory), Resolver);
                var processing = new ResponseProcessingService(Cache, _logger, _operation,
                    Mock.Of<IResponsePersistenceFactory>(), Metrics.Object, new UrlSanitizationService(), HostMetrics.Object);
                _transport = new HttpClient(new ResponseHandler(responses));
                Client = new HttpClientService(configuration, _logger, _operation, Cache,
                    new MemoryCacheService<IHttpResponseVariableHolder>(_memory), sessions, messages,
                    Metrics.Object, HostMetrics.Object, processing, variables, Resolver, _transport);
            }

            public HttpRequest CreateRequest(bool? freshness, bool global, bool capture = true)
            {
                var request = new HttpRequest(new HttpRequest.SetupCommand
                {
                    Url = new URL("https://example.test"), HttpMethod = "GET", CaptureEveryResponse = freshness
                }, _logger, _operation);
                if (capture)
                    request.SetCapture(new CaptureHandler(new CaptureHandler.SetupCommand
                    {
                        To = "Saved", As = "Json", MakeGlobal = global
                    }, _logger, _operation));
                return request;
            }

            public Task<string> CapturedValueAsync() =>
                Resolver.ResolvePlaceholdersAsync<string>("${Saved.Body.value}", Client.SessionId, CancellationToken.None);

            public void Dispose()
            {
                Client.Dispose();
                _transport.Dispose();
                _memory.Dispose();
            }
        }

        private sealed class ResponseHandler(IEnumerable<HttpResponseMessage> responses) : HttpMessageHandler
        {
            private readonly Queue<HttpResponseMessage> _responses = new(responses);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_responses.Dequeue());
        }
    }
}
