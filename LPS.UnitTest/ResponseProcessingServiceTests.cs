using System.Net;
using System.Text;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients.CachService;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SampleResponseServices;
using LPS.Infrastructure.LPSClients.URLServices;
using LPS.Infrastructure.Monitoring.Hosts;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Xunit;

namespace LPS.UnitTest
{
    public class ResponseProcessingServiceTests
    {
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
    }
}
