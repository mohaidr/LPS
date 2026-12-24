using System.Net;
using System.Reflection;
using System.Text.Json;
using Apis.Models;
using Apis.Services;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Interfaces;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Entity;
using LPS.Infrastructure.GRPCClients.Factory;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.Monitoring;
using LPS.Infrastructure.Monitoring.Cumulative;
using LPS.Infrastructure.Monitoring.Hosts;
using LPS.Infrastructure.Monitoring.Metrics;
using LPS.Infrastructure.Monitoring.MetricsServices;
using LPS.Infrastructure.Monitoring.Status;
using LPS.Infrastructure.Monitoring.Windowed;
using LPS.Infrastructure.Nodes;
using LPS.Infrastructure.PlaceHolderService;
using LPS.Infrastructure.Skip;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using LPS.Infrastructure.VariableServices.VariableHolders;
using LPS.UI.Core.Services;
using Moq;
using Xunit.Abstractions;
using LPS.Infrastructure.FailureEvaluator;
using LPS.Infrastructure.Monitoring.TerminationServices;
using LPS.Infrastructure.Monitoring.MetricsVariables;

namespace LPS.UnitTest;

public sealed class PageMetricsTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Stringify_PreservesAllMetricFamiliesIncludingZeroValues()
    {
        using var fixture = new Fixture();
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[1].Id, HttpStatusCode.OK, 20);
        await fixture.Service.FinalizeIterationMetricsAsync(fixture.Iteration.Id, CancellationToken.None);

        var metrics = fixture.Parent.OfType<BaseMetricAggregator>().ToDictionary(metric => metric.MetricType,
            metric => JsonSerializer.Deserialize<JsonElement>(metric.Stringify()));

        Assert.Equal(2, metrics[LPSMetricType.Throughput].GetProperty("RequestsCount").GetInt32());
        Assert.Equal(0, metrics[LPSMetricType.Throughput].GetProperty("FailedRequestsCount").GetInt32());
        Assert.Equal(20, metrics[LPSMetricType.Time].GetProperty("TotalTime").GetProperty("P90").GetDouble());
        Assert.Equal(30, metrics[LPSMetricType.DataTransmission].GetProperty("DataSent").GetDouble());
        Assert.Equal(2, metrics[LPSMetricType.ResponseCode].GetProperty("ResponseSummaries")[0].GetProperty("Count").GetInt32());
        Assert.All(metrics.Values, metric => Assert.False(metric.TryGetProperty("IterationName", out _)));
    }

    [Fact]
    public void Stringify_DoesNotHideSerializationErrors()
    {
        using var fixture = new Fixture();
        var aggregator = new SnapshotAggregator(fixture, new UnsupportedSnapshot());

        Assert.Throws<NotSupportedException>(() => aggregator.Stringify());
    }

    [Fact]
    public void Stringify_RejectsMissingSnapshotsExplicitly()
    {
        using var fixture = new Fixture();
        var aggregator = new SnapshotAggregator(fixture, null);

        var error = Assert.Throws<InvalidOperationException>(() => aggregator.Stringify());
        Assert.Equal("Dimension set is empty", error.Message);
    }

    [Theory]
    [InlineData("Throughput.RequestsCount", "2", "<> 1", EntityExecutionStatus.Failed)]
    [InlineData("Throughput.SuccessfulRequestCount", "2", "<> 1", EntityExecutionStatus.Failed)]
    [InlineData("Throughput.RequestsCount", "2", "<> 2", EntityExecutionStatus.Success)]
    [InlineData("Throughput.FailedRequestsCount", "0", "<> 0", EntityExecutionStatus.Success)]
    [InlineData("Duration.TotalTime.P90", "20", "< 0", EntityExecutionStatus.Success)]
    [InlineData("DataTransmission.DataSent", "30", "<> 30", EntityExecutionStatus.Success)]
    [InlineData("ResponseCode.ResponseSummaries[0].Count", "2", "<> 2", EntityExecutionStatus.Success)]
    public async Task FailureEvaluation_ResolvesPublishedMetricFieldsBeforeCachingTerminalStatus(
        string metricPath, string expectedValue, string condition, EntityExecutionStatus expectedStatus)
    {
        var placeholder = "${Metrics.Main.Sequence." + metricPath + "}";
        using var fixture = new Fixture(failureRules:
        [
            new FailureRule("ErrorRate > 0", ">= 400"),
            new FailureRule(null, expression: $"{placeholder} {condition}")
        ]);
        var variables = new VariableManager(fixture.Operation, fixture.Logger);
        var sessions = new SessionManager(fixture.Operation, fixture.Logger);
        var resolver = new PlaceholderResolverService(
            new PlaceholderProcessor([], sessions, variables, fixture.Operation, fixture.Logger),
            fixture.Operation, fixture.Logger);
        var publisher = new MetricsVariableService(variables, resolver, fixture.Logger, fixture.Operation);
        fixture.Variables.Setup(service => service.PutMetricAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string round, string iteration, string metric, string json, CancellationToken token) =>
                publisher.PutMetricAsync(round, iteration, metric, json, token));
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[1].Id, HttpStatusCode.OK, 20);
        var commands = new Mock<ICommandStatusMonitor<HttpIteration>>();
        commands.Setup(service => service.QueryAsync(fixture.Iteration))
            .ReturnsAsync(new List<CommandExecutionStatus> { CommandExecutionStatus.Completed });
        var fetcher = new Mock<IMetricFetcher>();
        fetcher.Setup(service => service.GetMetricValueAsync(It.IsAny<string>(), "ErrorRate",
                ">= 400", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);
        var evaluator = new ExpressionEvaluator(resolver, fixture.Master, fixture.Operation, fixture.Logger);
        var failure = new IterationFailureEvaluator(commands.Object, fixture.Master, fixture.Discovery,
            fixture.Logger, fixture.Operation, fetcher.Object, Mock.Of<IRuleService>(), evaluator);
        using var cancellation = new CancellationTokenSource();
        var status = new IterationStatusMonitor(Mock.Of<ITerminationCheckerService>(), failure,
            commands.Object, fixture.Live, cancellation, fixture.Logger, fixture.Service);

        Assert.Equal(expectedStatus, await status.GetTerminalStatusAsync(fixture.Iteration));
        Assert.Equal(expectedValue, await resolver.ResolvePlaceholdersAsync<string>(placeholder, "", CancellationToken.None));
        Assert.Equal(expectedStatus, await status.GetTerminalStatusAsync(fixture.Iteration));
        Mock.Get(fixture.Logger).Verify(logger => logger.LogAsync(
            It.Is<string>(message => message.Contains("Failed to evaluate the expression")),
            LPSLoggingLevel.Error, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureEvaluation_DefaultRulesCountEveryResponseBeforeCachingTerminalStatus(bool firstPageFails)
    {
        using var fixture = new Fixture(includeThirdPage: true);
        var pages = fixture.Iteration.HttpRequests;
        await fixture.RecordAsync(pages[0].Id, firstPageFails ? HttpStatusCode.InternalServerError : HttpStatusCode.OK, 10);
        await fixture.RecordAsync(pages[1].Id, HttpStatusCode.OK, 20);
        await fixture.RecordAsync(pages[2].Id, firstPageFails ? HttpStatusCode.OK : HttpStatusCode.InternalServerError, 30);
        var commands = new Mock<ICommandStatusMonitor<HttpIteration>>();
        commands.Setup(service => service.QueryAsync(fixture.Iteration))
            .ReturnsAsync(new List<CommandExecutionStatus> { CommandExecutionStatus.Completed });
        var rules = new Mock<IRuleService>();
        rules.Setup(service => service.IsErrorStatusCode(It.IsAny<HttpIteration>(), It.IsAny<string>(), It.IsAny<int>()))
            .Returns<HttpIteration, string, int>((_, _, code) => code >= 400);
        var fetcher = new MetricFetcher(Mock.Of<ICustomGrpcClientFactory>(),
            Mock.Of<IClusterConfiguration>(), fixture.Factory);
        var failure = new IterationFailureEvaluator(commands.Object, fixture.Master, fixture.Discovery,
            fixture.Logger, fixture.Operation, fetcher, rules.Object, Mock.Of<IExpressionEvaluator>());
        using var cancellation = new CancellationTokenSource();
        var status = new IterationStatusMonitor(Mock.Of<ITerminationCheckerService>(), failure,
            commands.Object, fixture.Live, cancellation, fixture.Logger, fixture.Service);

        Assert.True(await status.IsFailedAsync(fixture.Iteration));
        Assert.Equal(EntityExecutionStatus.Failed, await status.GetTerminalStatusAsync(fixture.Iteration));
        Assert.Equal(3, fixture.Parent.OfType<ResponseCodeMetricAggregator>().Single()
            .GetCumulativeData()!.ResponseSummaries.Sum(summary => summary.Count));
        Assert.True(fixture.Live.TryGetLatest(fixture.Iteration.Id, LPSMetricType.Throughput,
            out ThroughputMetricSnapshot throughput));
        Assert.Equal(3, throughput.RequestsCount);
        Assert.Equal(2, throughput.SuccessfulRequestCount);
        Assert.Equal(1, throughput.FailedRequestsCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureEvaluation_ReconcilesEveryResponseBeforeCachingTerminalStatus(bool firstPageFails)
    {
        using var fixture = new Fixture(includeThirdPage: true, failureRules: [new FailureRule("ErrorRate > 0.05")]);
        var pages = fixture.Iteration.HttpRequests;
        await fixture.RecordAsync(pages[0].Id, firstPageFails ? HttpStatusCode.InternalServerError : HttpStatusCode.OK, 10);
        await fixture.RecordAsync(pages[1].Id, HttpStatusCode.OK, 20);
        await fixture.RecordAsync(pages[2].Id, firstPageFails ? HttpStatusCode.OK : HttpStatusCode.InternalServerError, 30);
        var commands = new Mock<ICommandStatusMonitor<HttpIteration>>();
        commands.Setup(service => service.QueryAsync(fixture.Iteration))
            .ReturnsAsync(new List<CommandExecutionStatus> { CommandExecutionStatus.Completed });
        var fetcher = new Mock<IMetricFetcher>();
        fetcher.Setup(service => service.GetMetricValueAsync(It.IsAny<string>(), "ErrorRate",
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Assert.True(fixture.Live.TryGetLatest(fixture.Iteration.Id, LPSMetricType.ResponseCode, out ResponseCodeMetricSnapshot snapshot));
                Assert.Equal(3, snapshot.ResponseSummaries.Sum(summary => summary.Count));
                return 1d / 3;
            });
        var failure = new IterationFailureEvaluator(commands.Object, fixture.Master, fixture.Discovery,
            fixture.Logger, fixture.Operation, fetcher.Object, Mock.Of<IRuleService>(),
            Mock.Of<IExpressionEvaluator>());
        using var cancellation = new CancellationTokenSource();
        var status = new IterationStatusMonitor(Mock.Of<ITerminationCheckerService>(), failure,
            commands.Object, fixture.Live, cancellation, fixture.Logger, fixture.Service);

        Assert.Equal(EntityExecutionStatus.Failed, await status.GetTerminalStatusAsync(fixture.Iteration));
        Assert.Equal(EntityExecutionStatus.Failed, await status.GetTerminalStatusAsync(fixture.Iteration));
        fetcher.Verify(service => service.GetMetricValueAsync(It.IsAny<string>(), "ErrorRate",
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FailureEvaluation_DoesNotTurnQueryErrorsIntoSuccess()
    {
        using var fixture = new Fixture();
        var commands = new Mock<ICommandStatusMonitor<HttpIteration>>();
        commands.Setup(service => service.QueryAsync(fixture.Iteration))
            .ReturnsAsync(new List<CommandExecutionStatus> { CommandExecutionStatus.Completed });
        var failure = new Mock<IIterationFailureEvaluator>();
        failure.Setup(service => service.EvaluateFailureAsync(fixture.Iteration, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Metrics query failed"));
        using var cancellation = new CancellationTokenSource();
        var status = new IterationStatusMonitor(Mock.Of<ITerminationCheckerService>(), failure.Object,
            commands.Object, fixture.Live, cancellation, fixture.Logger, fixture.Service);

        Assert.Equal(EntityExecutionStatus.Failed, await status.GetTerminalStatusAsync(fixture.Iteration));
    }

    [Fact]
    public async Task TerminalStatus_DoesNotFinalizeMetricsWhileCommandsAreOngoing()
    {
        using var fixture = new Fixture();
        var commands = new Mock<ICommandStatusMonitor<HttpIteration>>();
        commands.Setup(service => service.QueryAsync(fixture.Iteration))
            .ReturnsAsync(new List<CommandExecutionStatus> { CommandExecutionStatus.Ongoing });
        var metrics = new Mock<IMetricsService>(MockBehavior.Strict);
        var failure = new Mock<IIterationFailureEvaluator>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        var status = new IterationStatusMonitor(Mock.Of<ITerminationCheckerService>(), failure.Object,
            commands.Object, fixture.Live, cancellation, fixture.Logger, metrics.Object);

        Assert.Equal(EntityExecutionStatus.Ongoing, await status.GetTerminalStatusAsync(fixture.Iteration));
        metrics.VerifyNoOtherCalls();
        failure.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TerminalStatus_DoesNotCacheSuccessWhenFinalMetricPublicationFails()
    {
        using var fixture = new Fixture();
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        fixture.Variables.Setup(service => service.PutMetricAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Final metric publication failed"));
        var commands = new Mock<ICommandStatusMonitor<HttpIteration>>();
        commands.Setup(service => service.QueryAsync(fixture.Iteration))
            .ReturnsAsync(new List<CommandExecutionStatus> { CommandExecutionStatus.Completed });
        var failure = new Mock<IIterationFailureEvaluator>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        var status = new IterationStatusMonitor(Mock.Of<ITerminationCheckerService>(), failure.Object,
            commands.Object, fixture.Live, cancellation, fixture.Logger, fixture.Service);

        Assert.Equal(EntityExecutionStatus.Failed, await status.GetTerminalStatusAsync(fixture.Iteration));
        Assert.Equal(EntityExecutionStatus.Failed, await status.GetTerminalStatusAsync(fixture.Iteration));
        failure.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Termination_DoesNotEvaluateMetricsBeforeDiscoveryRegistration()
    {
        using var fixture = new Fixture();
        var iteration = new HttpIteration(new HttpIteration.SetupCommand
        {
            Name = "Not registered", Mode = IterationMode.R, RequestCount = 1,
            TerminationRules = [new TerminationRule("ErrorRate > 0.1", TimeSpan.Zero)]
        }, Mock.Of<IExpressionEvaluator>(), fixture.Logger, fixture.Operation);
        iteration.SetHttpRequest(new HttpRequest(new HttpRequest.SetupCommand
        {
            Url = new URL("https://example.com"), HttpMethod = "GET"
        }, fixture.Logger, fixture.Operation));
        var fetcher = new Mock<IMetricFetcher>(MockBehavior.Strict);
        var termination = new HttpIterationTerminationCheckerService(fixture.Discovery,
            Mock.Of<ICustomGrpcClientFactory>(), Mock.Of<IClusterConfiguration>(), fixture.Master,
            fixture.Logger, fixture.Operation, fetcher.Object, Mock.Of<IExpressionEvaluator>());

        Assert.False(await termination.IsTerminationRequiredAsync(iteration));
        fetcher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("https://default.example/api", "https://other.example/cart?item=1", "https://other.example/cart?item=1")]
    [InlineData("https://default.example/api", "/cart", "https://default.example/api/cart")]
    [InlineData(null, "https://other.example/cart", "https://other.example/cart")]
    public async Task MessageBuilding_ResolvesCapturedPageUrlsBeforeApplyingTheInheritedBase(
        string? baseUrl, string resolved, string expected)
    {
        var logger = Mock.Of<ILogger>();
        var operation = Mock.Of<IRuntimeOperationIdProvider>();
        var sequenceUrl = new RequestSequenceUrl(baseUrl, "${Next}");
        var request = new HttpRequest(new HttpRequest.SetupCommand
        {
            Url = new URL(sequenceUrl.Url), SequenceUrl = sequenceUrl, HttpMethod = "GET", HttpVersion = "1.1"
        }, logger, operation);
        var resolver = new Mock<IPlaceholderResolverService>();
        resolver.Setup(service => service.ResolvePlaceholdersAsync<string>(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, CancellationToken>((value, _, _) => Task.FromResult(value == "${Next}" ? resolved : value));
        var builder = new MessageService(Mock.Of<IHttpHeadersService>(), logger, operation,
            Mock.Of<ICacheService<long>>(), resolver.Object);

        var (message, _) = await builder.BuildAsync((HttpRequest)request.Clone(), "user-1");
        using (message)
            Assert.Equal(expected, message.RequestUri!.AbsoluteUri);
        if (RequestSequenceUrl.IsAbsolute(resolved) && baseUrl != null)
            resolver.Verify(service => service.ResolvePlaceholdersAsync<string>(baseUrl,
                It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MultiHostCounts_AttributeActualResponsesEvenWhenOnePageChangesHosts()
    {
        using var fixture = new Fixture();
        var first = fixture.Iteration.HttpRequests[0].Id;
        var second = fixture.Iteration.HttpRequests[1].Id;
        var hostA = new Uri("https://example.com");
        var hostB = new Uri("https://other.example.com");
        await fixture.RecordAsync(first, HttpStatusCode.OK, 10, hostA);
        await fixture.RecordAsync(first, HttpStatusCode.ServiceUnavailable, 20, hostB);
        await fixture.RecordAsync(first, HttpStatusCode.InternalServerError, 30, hostA);
        await fixture.RecordAsync(first, HttpStatusCode.OK, 40, hostB);
        await fixture.RecordAsync(second, HttpStatusCode.OK, 50, hostA);
        await fixture.RecordAsync(second, HttpStatusCode.OK, 60, hostA);
        await fixture.ReconcileAsync();

        var parent = fixture.Parent.OfType<ThroughputMetricAggregator>().Single().GetCumulativeData(out _)!;
        Assert.Equal(6, parent.RequestsCount);
        Assert.Equal(4, parent.SuccessfulRequestCount);
        Assert.Equal(2, parent.FailedRequestsCount);
        var firstHost = fixture.HostFactory.GetOrCreate(hostA).GetCumulativeSnapshot(new HostFailureCounts(4, 2));
        var secondHost = fixture.HostFactory.GetOrCreate(hostB).GetCumulativeSnapshot(new HostFailureCounts(4, 2));
        Assert.Equal(4, firstHost.Throughput.RequestsCount);
        Assert.Equal(3, firstHost.Throughput.SuccessfulRequestCount);
        Assert.Equal(1, firstHost.Throughput.FailedRequestsCount);
        Assert.Equal(2, secondHost.Throughput.RequestsCount);
        Assert.Equal(1, secondHost.Throughput.SuccessfulRequestCount);
        Assert.Equal(1, secondHost.Throughput.FailedRequestsCount);
        Assert.Equal(4, fixture.Factory.GetPages(fixture.Iteration.Id)[0].GetCumulativeSnapshot().Throughput!.RequestsCount);
        var window = fixture.HostFactory.GetOrCreate(hostB).GetWindowedSnapshotAndReset(new HostFailureCounts(4, 2));
        Assert.Equal(1, window.Throughput.SuccessfulRequestCount);
        Assert.Equal(1, window.Throughput.FailedRequestsCount);
        Assert.Equal(0, fixture.HostFactory.GetOrCreate(hostB).GetWindowedSnapshotAndReset(default).Throughput.SuccessfulRequestCount);
    }

    [Fact]
    public async Task HostOutcomes_UseIterationErrorStatusRulesInsteadOfHttpSuccess()
    {
        using var fixture = new Fixture(errorStatus: code => code == 200);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[1].Id, HttpStatusCode.InternalServerError, 20);
        var host = fixture.HostFactory.GetOrCreate(new Uri("https://example.com")).GetCumulativeSnapshot(default);
        Assert.Equal(1, host.Throughput.SuccessfulRequestCount);
        Assert.Equal(1, host.Throughput.FailedRequestsCount);
    }

    [Fact]
    public async Task ConfiguredHostAttribution_RejectsMissingRequestIdsExplicitly()
    {
        using var fixture = new Fixture();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.HostFactory.ClassifyResponseAsync(Guid.Empty, 200, CancellationToken.None).AsTask());
        Assert.Contains("matching builds", exception.Message);
    }

    [Fact]
    public async Task HostAttribution_TranslatesWorkerRequestIdsThroughEntityDiscovery()
    {
        using var fixture = new Fixture();
        var request = fixture.Iteration.HttpRequests[1];
        var workerRequestId = Guid.NewGuid();
        var worker = Mock.Of<INodeMetadata>(metadata => metadata.NodeType == NodeType.Worker);
        fixture.Discovery.AddEntityDiscoveryRecord(request.Url.Url, Guid.NewGuid(), Guid.NewGuid(), workerRequestId,
            Mock.Of<INode>(node => node.Metadata == worker));
        var service = new HostMetricsService(fixture.Master, fixture.HostFactory, fixture.Discovery,
            Mock.Of<IClusterConfiguration>(), Mock.Of<ICustomGrpcClientFactory>());
        var host = HostKey.From(new Uri("https://worker-target.example"));
        await service.IncreaseConnectionsCountAsync(host, workerRequestId, CancellationToken.None);
        await service.UpdateResponseAsync(host, workerRequestId, new HttpResponse.SetupCommand
        {
            StatusCode = HttpStatusCode.ServiceUnavailable
        }, CancellationToken.None);
        var snapshot = fixture.HostFactory.GetOrCreate(host).GetCumulativeSnapshot(default);
        Assert.Equal(1, snapshot.Throughput.RequestsCount);
        Assert.Equal(1, snapshot.Throughput.FailedRequestsCount);
        Assert.Equal(0, snapshot.Throughput.SuccessfulRequestCount);
    }

    [Fact]
    public async Task HttpClientTcpTelemetry_DoesNotTurnSixSuccessfulPageResponsesIntoSyntheticFailures()
    {
        using var fixture = new Fixture(includeThirdPage: true);
        using var handler = new SuccessfulResponseHandler();
        using var transport = new HttpClient(handler);
        var client = CreateClient(fixture, transport);
        var responses = new List<HttpResponse>();
        for (var repetition = 0; repetition < 2; repetition++)
        {
            fixture.Factory.GetSequence(fixture.Iteration.Id).RecordStarted();
            foreach (var request in fixture.Iteration.HttpRequests)
                responses.Add(await client.SendAsync(request));
            fixture.Factory.GetSequence(fixture.Iteration.Id).RecordFinished(10, true);
        }
        await fixture.ReconcileAsync();
        var parent = fixture.Parent.OfType<ThroughputMetricAggregator>().Single().GetCumulativeData(out _)!;
        var pages = fixture.Factory.GetPages(fixture.Iteration.Id).Select(page => page.GetCumulativeSnapshot()).ToArray();
        output.WriteLine($"Actual attempts={handler.RequestsCount}; parent requests={parent.RequestsCount}, successes={parent.SuccessfulRequestCount}, failures={parent.FailedRequestsCount}");
        output.WriteLine($"Returned statuses: {string.Join(", ", responses.Select(response => (int)response.StatusCode))}");
        Assert.Equal(6, handler.RequestsCount);
        Assert.Equal(6, parent.RequestsCount);
        Assert.Equal(6, parent.SuccessfulRequestCount);
        Assert.Equal(0, parent.FailedRequestsCount);
        Assert.Equal(0, parent.ErrorRate);
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        var parentResponses = fixture.Parent.OfType<ResponseCodeMetricAggregator>().Single().GetCumulativeData()!;
        var success = Assert.Single(parentResponses.ResponseSummaries);
        Assert.Equal(200, success.HttpStatusCode);
        Assert.Equal(6, success.Count);
        var parentDuration = fixture.Parent.OfType<DurationMetricAggregator>().Single().GetCumulativeData()!;
        Assert.Equal(parentDuration.TotalTime!.Sum / 6, parentDuration.TotalTime.Average);
        Assert.Equal(6, parentDuration.ReceivingTime!.Sum);
        Assert.Equal(18, parentDuration.TCPHandshakeTime!.Sum);
        Assert.Equal(3, parentDuration.TCPHandshakeTime.Average);
        Assert.All(pages, page =>
        {
            Assert.Equal(2, page.Throughput!.RequestsCount);
            Assert.Equal(2, page.Throughput.SuccessfulRequestCount);
            Assert.Equal(0, page.Throughput.FailedRequestsCount);
            Assert.Equal(page.Duration!.TotalTime!.Sum / 2, page.Duration.TotalTime.Average);
            Assert.Equal(2, page.Duration.ReceivingTime!.Sum);
            Assert.Equal(6, page.Duration.TCPHandshakeTime!.Sum);
            Assert.Equal(3, page.Duration.TCPHandshakeTime.Average);
            Assert.Equal(2, Assert.Single(page.ResponseCodes!.ResponseSummaries).Count);
        });
        var host = fixture.HostFactory.GetOrCreate(new Uri("https://example.com"))
            .GetCumulativeSnapshot(new HostFailureCounts(6, 0));
        Assert.Equal(6, host.Throughput.RequestsCount);
        Assert.Equal(6, host.Throughput.SuccessfulRequestCount);
        Assert.Equal(0, host.Throughput.FailedRequestsCount);
        Assert.Equal(2, fixture.Factory.GetSequence(fixture.Iteration.Id).GetCumulativeData().CompletedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplitHistoryFiles_PreservePageCountsAndLegacyMetricShapes(bool sequence)
    {
        using var fixture = new Fixture(includeThirdPage: true);
        if (!sequence) fixture.Iteration.SetHttpRequest(fixture.Iteration.HttpRequests[0]);
        var windowStore = new HistoricalWindowedMetricDataStore(fixture.Logger, fixture.Operation);
        var cumulativeStore = new HistoricalCumulativeMetricDataStore(fixture.Logger, fixture.Operation);
        Func<Task>? close = null, push = null;
        var windows = new Mock<IWindowedMetricsCoordinator>();
        windows.SetupAdd(value => value.OnWindowClosed += It.IsAny<Func<Task>>()).Callback<Func<Task>>(handler => close = handler);
        var cumulative = new Mock<ICumulativeMetricsCoordinator>();
        cumulative.SetupAdd(value => value.OnPushInterval += It.IsAny<Func<Task>>()).Callback<Func<Task>>(handler => push = handler);
        fixture.Factory.Clear();
        using var monitor = new MetricsDataMonitor(fixture.Logger, fixture.Operation, fixture.Factory,
            new WindowedMetricsQueue(), windowStore, windows.Object, new CumulativeMetricsQueue(), cumulativeStore,
            cumulative.Object, fixture.Status.Object, Mock.Of<IPlanExecutionContext>(), Mock.Of<ICoolingTracker>(),
            fixture.Master, Mock.Of<IClusterConfiguration>(), Mock.Of<ICustomGrpcClientFactory>());
        Assert.True(await monitor.TryRegisterAsync("Main", fixture.Iteration));
        using var transport = new HttpClient(new SuccessfulResponseHandler());
        var client = CreateClient(fixture, transport);
        for (var repetition = 0; repetition < 2; repetition++)
        {
            if (sequence) await monitor.RecordSequenceStartedAsync(fixture.Iteration, CancellationToken.None);
            foreach (var request in fixture.Iteration.HttpRequests)
                Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
            if (sequence) await monitor.RecordSequenceFinishedAsync(fixture.Iteration, 10, true, CancellationToken.None);
        }
        fixture.StatusValue = EntityExecutionStatus.Success;
        await push!();
        await close!();
        var round = new Round(new Round.SetupCommand { Name = "Main", NumberOfClients = 1 },
            fixture.Logger, Mock.Of<IMetricsDataMonitor>(), fixture.Operation);
        round.AddIteration(fixture.Iteration);
        var plan = new Plan(new Plan.SetupCommand { Name = $"PageHistory_{Guid.NewGuid():N}" },
            fixture.Logger, fixture.Operation, Mock.Of<IPlaceholderResolverService>());
        plan.AddRound(round);
        using var cancellation = new CancellationTokenSource();
        var service = new TestExecutionService(
            logger: fixture.Logger, runtimeOperationIdProvider: fixture.Operation,
            clusterConfiguration: null!, nodeRegistry: null!, entityDiscoveryService: null!,
            placeholderResolverService: Mock.Of<IPlaceholderResolverService>(), variableManager: null!,
            lpsMonitoringEnroller: null!, httpClientManager: null!, skippedRequestReporter: null!, config: null!,
            watchdog: null!, dashboardService: null!, httpIterationExecutionCommandStatusMonitor: null!,
            runtimeEntityRegistryService: null!, customGrpcClientFactory: null!, iterationStatusMonitor: null!,
            skipIfEvaluator: null!, variableFactory: null!, metricStore: fixture.Live,
            windowedMetricStore: windowStore, cumulativeMetricStore: cumulativeStore, nodeMetaData: fixture.Master,
            windowedMetricsCoordinator: windows.Object, cumulativeMetricsCoordinator: cumulative.Object,
            planContext: null!, httpIterationExecutionCommandRepository: null!, warmUpService: null!,
            hostMetricsAggregatorFactory: fixture.HostFactory, cts: cancellation);
        var metricsRoot = Path.GetFullPath("Metrics");
        var createdMetricsRoot = !Directory.Exists(metricsRoot);
        try
        {
            var persist = typeof(TestExecutionService).GetMethod("PersistAllSnapshotsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)persist.Invoke(service, new object[] { plan, CancellationToken.None })!;
            var directory = Assert.Single(Directory.GetDirectories(metricsRoot, $"{plan.Name}_*"));
            var files = Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories)
                .Where(file => !Path.GetFileName(file).EndsWith("_HostCumulative.json")).ToArray();
            Assert.Equal(8, files.Length);
            foreach (var file in files)
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file));
                var snapshot = document.RootElement.EnumerateArray().Last();
                var metric = snapshot.GetProperty("Metric");
                Assert.True(snapshot.TryGetProperty(file.Contains("_Windowed_") ? "WindowSequence" : "Timestamp", out _));
                if (file.EndsWith("_Throughput.json"))
                {
                    Assert.Equal(sequence ? 6 : 2, metric.GetProperty("RequestsCount").GetInt64());
                    Assert.Equal(0, metric.GetProperty("FailedRequestsCount").GetInt64());
                }
                if (file.EndsWith("_ResponseCode.json"))
                {
                    var success = Assert.Single(metric.GetProperty("ResponseSummaries").EnumerateArray());
                    if (file.Contains("_Windowed_"))
                        Assert.Equal(nameof(HttpStatusCode.OK), success.GetProperty("HttpStatusCode").GetString());
                    else
                        Assert.Equal(200, success.GetProperty("HttpStatusCode").GetInt32());
                    Assert.Equal(sequence ? 6 : 2, success.GetProperty("Count").GetInt64());
                }
                if (sequence)
                {
                    var pages = snapshot.GetProperty("Pages").EnumerateArray().ToArray();
                    Assert.Equal(fixture.Iteration.HttpRequests.Select(request => request.Id),
                        pages.Select(page => page.GetProperty("PageId").GetGuid()));
                    Assert.Equal(new long[] { 2, 2, 2 },
                        pages.Select(page => page.GetProperty("Throughput").GetProperty("RequestsCount").GetInt64()));
                    Assert.All(pages, page =>
                        Assert.Equal(0, page.GetProperty("Throughput").GetProperty("FailedRequestsCount").GetInt64()));
                    Assert.Equal(2, snapshot.GetProperty("Sequence").GetProperty("CompletedCount").GetInt64());
                }
                else
                {
                    Assert.False(snapshot.TryGetProperty("Pages", out _));
                    Assert.False(snapshot.TryGetProperty("Sequence", out _));
                }
            }
        }
        finally
        {
            if (Directory.Exists(metricsRoot))
            {
                foreach (var directory in Directory.GetDirectories(metricsRoot, $"{plan.Name}_*"))
                    Directory.Delete(directory, true);
                if (createdMetricsRoot && !Directory.EnumerateFileSystemEntries(metricsRoot).Any())
                    Directory.Delete(metricsRoot);
            }
        }
    }

    [Fact]
    public async Task Observations_AreAttributedOnceToParentAndMatchingPage_WithoutOverwritingRuleMetrics()
    {
        using var fixture = new Fixture();
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.InternalServerError, 20);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[1].Id, HttpStatusCode.ServiceUnavailable, 30);
        await fixture.ReconcileAsync();
        var parent = fixture.Parent.OfType<ThroughputMetricAggregator>().Single().GetCumulativeData(out _)!;
        var pages = fixture.Factory.GetPages(fixture.Iteration.Id).Select(page => page.GetCumulativeSnapshot()).ToArray();

        Assert.Equal(3, parent.RequestsCount);
        Assert.Equal(1, parent.SuccessfulRequestCount);
        Assert.Equal(2, parent.FailedRequestsCount);
        Assert.Equal(new long[] { 2, 1 }, pages.Select(page => page.Throughput!.RequestsCount));
        Assert.Equal(new long[] { 1, 0 }, pages.Select(page => page.Throughput!.SuccessfulRequestCount));
        Assert.Equal(new long[] { 1, 1 }, pages.Select(page => page.Throughput!.FailedRequestsCount));
        Assert.Equal(60, fixture.Parent.OfType<DurationMetricAggregator>().Single().GetCumulativeData()!.TotalTime!.Sum);
        Assert.Equal(new double[] { 30, 30 }, pages.Select(page => page.Duration!.TotalTime!.Sum));
        Assert.Equal(0, fixture.Parent.OfType<DataTransmissionMetricAggregator>().Single().GetCumulativeData()!.DataReceived);
        Assert.Equal(new double[] { 300, 300 }, pages.Select(page => page.DataTransmission!.DataReceived));
        Assert.Equal(3, fixture.HostFactory.GetOrCreate(new Uri("https://example.com")).GetCumulativeSnapshot(new HostFailureCounts(1, 2)).Throughput.RequestsCount);
        Assert.Equal(new[] { "First page", "Page 2" }, pages.Select(page => page.PageName));
        Assert.Single(fixture.Live.Iterations);
        fixture.Variables.Verify(service => service.PutMetricAsync("Main", "Sequence", It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(6));
        Assert.All(pages, page => Assert.True(fixture.Live.TryGetLatest(page.PageId, out _)));

        var runtimeEntityRegistryService = new Mock<IRuntimeEntityRegistryService>();
        runtimeEntityRegistryService.Setup(service => service.Query<HttpIteration>(null)).Returns(new[] { fixture.Iteration });
        var ui = new MetricsUiService(fixture.Live, fixture.Status.Object, runtimeEntityRegistryService.Object, fixture.Operation, fixture.Logger, fixture.Factory);
        var dto = Assert.Single(await ui.LatestForIterationAsync(fixture.Iteration.Id));
        Assert.Equal(3, dto.ConnectionMetrics!.RequestsCount);
        Assert.Equal(new[] { 2, 1 }, dto.Pages!.Select(page => page.ConnectionMetrics!.RequestsCount));
        Assert.Equal(0, dto.Sequence!.StartedCount);
        Assert.Equal(fixture.Iteration.Id, dto.IterationId);
        Assert.True(fixture.Live.Remove(fixture.Iteration.Id));
        Assert.False(fixture.Live.TryGetLatest(pages[0].PageId, out _));
    }

    [Fact]
    public async Task HostRollup_TracksAndFoldsOnlyTheHostPageScopes()
    {
        using var fixture = new Fixture();
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.InternalServerError, 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[1].Id, HttpStatusCode.ServiceUnavailable, 10);
        await fixture.ReconcileAsync();
        Func<Task>? push = null;
        var coordinator = new Mock<ICumulativeMetricsCoordinator>();
        coordinator.SetupAdd(value => value.OnPushInterval += It.IsAny<Func<Task>>())
            .Callback<Func<Task>>(handler => push = handler);
        var queue = new HostCumulativeMetricsQueue();
        using var hosts = new HostMetricsAggregatorFactory(new HostWindowedMetricsQueue(),
            Mock.Of<IWindowedMetricsCoordinator>(), queue, coordinator.Object, fixture.Factory,
            Mock.Of<IRuntimeEntityRegistryService>(), fixture.Status.Object, fixture.Live);
        var host = HostKey.From(new Uri("https://example.com"));
        hosts.GetOrCreate(host, fixture.Iteration.HttpRequests[0].Id);
        var aggregator = hosts.GetOrCreate(host, fixture.Iteration.HttpRequests[1].Id);
        for (var index = 0; index < 3; index++)
        {
            await aggregator.IncreaseConnectionsCountAsync(CancellationToken.None);
            await aggregator.DecreaseConnectionsCountAsync(CancellationToken.None);
        }
        fixture.StatusValue = EntityExecutionStatus.Success;
        await push!();
        Assert.True(queue.Reader.TryRead(out var snapshot));
        Assert.Equal(3, snapshot!.Throughput.RequestsCount);
        Assert.Equal(1, snapshot.Throughput.SuccessfulRequestCount);
        Assert.Equal(2, snapshot.Throughput.FailedRequestsCount);
        Assert.True(snapshot.IsFinal);
    }

    [Fact]
    public async Task PageCollection_DoesNotRecomputeOrRepublishExistingIterationMetrics()
    {
        using var fixture = new Fixture();
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        var throughput = fixture.Parent.OfType<ThroughputMetricAggregator>().Single();
        var transmission = fixture.Parent.OfType<DataTransmissionMetricAggregator>().Single();
        var beforeThroughput = throughput.GetCumulativeData(out _)!;
        var beforeTransmission = transmission.GetCumulativeData()!;
        fixture.Variables.Invocations.Clear();
        Func<Task>? push = null;
        var coordinator = new Mock<ICumulativeMetricsCoordinator>();
        coordinator.SetupAdd(value => value.OnPushInterval += It.IsAny<Func<Task>>())
            .Callback<Func<Task>>(handler => push = handler);
        var queue = new CumulativeMetricsQueue();
        using var collector = new CumulativeIterationMetricsCollector(fixture.Iteration, "Main", queue,
            Mock.Of<IHistoricalCumulativeMetricDataStore>(), coordinator.Object, fixture.Status.Object, Mock.Of<IPlanExecutionContext>())
        {
            ThroughputAggregator = throughput,
            DurationAggregator = fixture.Parent.OfType<DurationMetricAggregator>().Single(),
            ResponseCodeAggregator = fixture.Parent.OfType<ResponseCodeMetricAggregator>().Single(),
            DataTransmissionAggregator = transmission,
            Pages = fixture.Factory.GetPages(fixture.Iteration.Id),
            AttributionGate = fixture.Factory.GetAttributionGate(fixture.Iteration.Id)
        };

        await push!();

        Assert.True(queue.Reader.TryRead(out var snapshot));
        Assert.Equal(beforeThroughput.RequestsCount, snapshot!.Throughput!.RequestsCount);
        Assert.Equal(beforeThroughput.SuccessfulRequestCount, snapshot.Throughput.SuccessfulRequestCount);
        Assert.Equal(beforeTransmission.DataReceived, snapshot.DataTransmission!.DataReceived);
        Assert.Equal(beforeTransmission.AverageDataReceived, snapshot.DataTransmission.AverageDataReceived);
        Assert.Equal(1, snapshot.Pages![0].Throughput!.RequestsCount);
        Assert.Equal(100, snapshot.Pages[0].DataTransmission!.DataReceived);
        Assert.Empty(fixture.Variables.Invocations);
    }

    [Fact]
    public async Task FinalCollection_RefreshesParentTransferToPageTotalsWithoutExtraLivePublications()
    {
        using var fixture = new Fixture(includeThirdPage: true);
        var received = new[] { 37d, 36d, 40d };
        for (var repetition = 0; repetition < 2; repetition++)
        {
            for (var page = 0; page < fixture.Iteration.HttpRequests.Count; page++)
            {
                var request = fixture.Iteration.HttpRequests[page];
                await fixture.RecordAsync(request.Id, HttpStatusCode.OK, 0);
                Assert.True(await fixture.Service.TryUpdateDataReceivedAsync(request.Id, received[page], CancellationToken.None));
                Assert.True(await fixture.Service.TryUpdateDataSentAsync(request.Id, page + 1, CancellationToken.None));
            }
        }
        var transmission = fixture.Parent.OfType<DataTransmissionMetricAggregator>().Single();
        Assert.Equal(0, transmission.GetCumulativeData()!.DataReceived);
        Assert.True(fixture.Live.TryGetLatest<DataTransmissionMetricSnapshot>(fixture.Iteration.Id,
            LPSMetricType.DataTransmission, out var liveBefore));
        fixture.Variables.Invocations.Clear();
        Func<Task>? push = null;
        var coordinator = new Mock<ICumulativeMetricsCoordinator>();
        coordinator.SetupAdd(value => value.OnPushInterval += It.IsAny<Func<Task>>())
            .Callback<Func<Task>>(handler => push = handler);
        var queue = new CumulativeMetricsQueue();
        var history = new HistoricalCumulativeMetricDataStore(fixture.Logger, fixture.Operation);
        using var collector = new CumulativeIterationMetricsCollector(fixture.Iteration, "Main", queue,
            history, coordinator.Object, fixture.Status.Object, Mock.Of<IPlanExecutionContext>())
        {
            ThroughputAggregator = fixture.Parent.OfType<ThroughputMetricAggregator>().Single(),
            DurationAggregator = fixture.Parent.OfType<DurationMetricAggregator>().Single(),
            ResponseCodeAggregator = fixture.Parent.OfType<ResponseCodeMetricAggregator>().Single(),
            DataTransmissionAggregator = transmission,
            Pages = fixture.Factory.GetPages(fixture.Iteration.Id),
            AttributionGate = fixture.Factory.GetAttributionGate(fixture.Iteration.Id)
        };
        await push!();
        Assert.True(queue.Reader.TryRead(out var regular));
        Assert.False(regular!.IsFinal);
        Assert.Equal(0, regular.DataTransmission!.DataReceived);
        Assert.Equal(226, regular.Pages!.Sum(page => page.DataTransmission!.DataReceived));
        Assert.Empty(fixture.Variables.Invocations);

        fixture.StatusValue = EntityExecutionStatus.Success;
        await push();
        await push();

        Assert.True(history.TryGetLatest(fixture.Iteration.Id, out var final));
        Assert.True(final!.IsFinal);
        Assert.Equal(6, final.Throughput!.RequestsCount);
        Assert.Equal(226, final.DataTransmission!.DataReceived);
        Assert.Equal(12, final.DataTransmission.DataSent);
        Assert.Equal(final.Pages!.Sum(page => page.DataTransmission!.DataReceived), final.DataTransmission.DataReceived);
        Assert.Equal(final.Pages.Sum(page => page.DataTransmission!.DataSent), final.DataTransmission.DataSent);
        Assert.Equal(226d / 6, final.DataTransmission.AverageDataReceived);
        Assert.Equal(2, final.DataTransmission.AverageDataSent);
        Assert.Equal(2, history.GetCount(fixture.Iteration.Id));
        fixture.Variables.Verify(service => service.PutMetricAsync("Main", "Sequence", "DataTransmission",
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.True(fixture.Live.TryGetLatest<DataTransmissionMetricSnapshot>(fixture.Iteration.Id,
            LPSMetricType.DataTransmission, out var liveAfter));
        Assert.Same(liveBefore, liveAfter);
        Assert.Equal(0, liveAfter!.DataReceived);
    }

    [Fact]
    public async Task NormalPublishing_PreservesExactParentAndPageTransmissionTotals()
    {
        using var fixture = new Fixture(publishIntervalMs: 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 20);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[1].Id, HttpStatusCode.OK, 30);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!fixture.Live.TryGetLatest<DataTransmissionMetricSnapshot>(fixture.Iteration.Id, LPSMetricType.DataTransmission, out var latest)
            || latest!.DataReceived != 600)
        {
            Assert.True(DateTime.UtcNow < deadline, "The normal parent publication timer did not publish its observations.");
            await Task.Delay(10);
        }
        await fixture.ReconcileAsync();
        var parent = fixture.Parent.OfType<DataTransmissionMetricAggregator>().Single().GetCumulativeData()!;
        var pages = fixture.Factory.GetPages(fixture.Iteration.Id).Select(page => page.GetCumulativeSnapshot()).ToArray();

        Assert.Equal(600, parent.DataReceived);
        Assert.Equal(60, parent.DataSent);
        Assert.Equal(new double[] { 300, 300 }, pages.Select(page => page.DataTransmission!.DataReceived));
        Assert.Equal(new double[] { 30, 30 }, pages.Select(page => page.DataTransmission!.DataSent));
    }

    [Fact]
    public async Task Collectors_PersistOrderedPagesAndSequenceCountsAcrossIdleWindowsAndFinalization()
    {
        using var fixture = new Fixture();
        var windowQueue = new WindowedMetricsQueue();
        var cumulativeQueue = new CumulativeMetricsQueue();
        var windowStore = new HistoricalWindowedMetricDataStore(fixture.Logger, fixture.Operation);
        var cumulativeStore = new HistoricalCumulativeMetricDataStore(fixture.Logger, fixture.Operation);
        Func<Task>? close = null, push = null;
        var windowCoordinator = new Mock<IWindowedMetricsCoordinator>();
        windowCoordinator.SetupAdd(value => value.OnWindowClosed += It.IsAny<Func<Task>>())
            .Callback<Func<Task>>(handler => close = handler);
        var cumulativeCoordinator = new Mock<ICumulativeMetricsCoordinator>();
        cumulativeCoordinator.SetupAdd(value => value.OnPushInterval += It.IsAny<Func<Task>>())
            .Callback<Func<Task>>(handler => push = handler);
        using var monitor = new MetricsDataMonitor(fixture.Logger, fixture.Operation, fixture.Factory,
            windowQueue, windowStore, windowCoordinator.Object, cumulativeQueue, cumulativeStore,
            cumulativeCoordinator.Object, fixture.Status.Object, Mock.Of<IPlanExecutionContext>(),
            Mock.Of<ICoolingTracker>(), fixture.Master, Mock.Of<IClusterConfiguration>(), Mock.Of<ICustomGrpcClientFactory>());
        // Registration creates the factory entry and both collectors.
        fixture.Factory.Clear();
        Assert.True(await monitor.TryRegisterAsync("Main", fixture.Iteration));
        fixture.StatusValue = EntityExecutionStatus.Ongoing;
        await monitor.RecordSequenceStartedAsync(fixture.Iteration, CancellationToken.None);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.OK, 10);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[1].Id, HttpStatusCode.OK, 20);
        await monitor.RecordSequenceFinishedAsync(fixture.Iteration, 40, true, CancellationToken.None);
        await close!();
        await close();
        await monitor.RecordSequenceStartedAsync(fixture.Iteration, CancellationToken.None);
        await fixture.RecordAsync(fixture.Iteration.HttpRequests[0].Id, HttpStatusCode.InternalServerError, 5);
        await monitor.RecordSequenceFinishedAsync(fixture.Iteration, 7, false, CancellationToken.None);
        fixture.StatusValue = EntityExecutionStatus.Cancelled;
        await push!();
        await close();
        await push();
        await close();

        Assert.True(windowStore.TryGet(fixture.Iteration.Id, out var windows));
        Assert.Equal(3, windows.Count);
        Assert.Equal(new[] { 2, 0, 1 }, windows.Select(window => window.Throughput!.RequestsCount));
        Assert.Equal(new[] { 1, 0, 1 }, windows.Select(window => window.Pages![0].Throughput!.RequestsCount));
        Assert.Equal(new[] { 1, 0, 0 }, windows.Select(window => window.Pages![1].Throughput!.RequestsCount));
        Assert.True(windows[1].IsIdle);
        Assert.Equal(0, windows[1].Sequence!.StartedCount);
        Assert.Equal(1, windows[2].Sequence!.InterruptedCount);
        Assert.Equal(7, windows[2].Sequence!.Duration.Sum);
        Assert.True(cumulativeStore.TryGetLatest(fixture.Iteration.Id, out var final));
        Assert.True(final!.IsFinal);
        Assert.Equal(3, final.Throughput!.RequestsCount);
        Assert.Equal(new long[] { 2, 1 }, final.Pages!.Select(page => page.Throughput!.RequestsCount));
        Assert.Equal(2, final.Sequence!.StartedCount);
        Assert.Equal(1, final.Sequence.CompletedCount);
        Assert.Equal(1, final.Sequence.InterruptedCount);
        Assert.Equal(47, final.Sequence.Duration.Sum);
        Assert.Equal(2, final.Sequence.Duration.Count);
        Assert.Single(cumulativeStore.IterationIds);
        Assert.Equal(1, cumulativeStore.GetCount(fixture.Iteration.Id));
    }

    [Fact]
    public async Task RealStatusDiscovery_FinalizesSixAttemptsWithThreePageRecords()
    {
        using var fixture = new Fixture(includeThirdPage: true);
        var commandStatus = CommandExecutionStatus.Ongoing;
        var command = new Mock<IAsyncCommand<HttpIteration>>();
        command.SetupGet(value => value.Status).Returns(() => commandStatus);
        var commands = new Mock<ICommandRepository<HttpIteration, IAsyncCommand<HttpIteration>>>();
        commands.Setup(value => value.GetCommands(fixture.Iteration)).Returns(new[] { command.Object });
        var registry = new Mock<INodeRegistry>();
        registry.Setup(value => value.Query(It.IsAny<Func<INode, bool>>())).Returns(Array.Empty<INode>());
        var commandMonitor = new HttpIterationCommandStatusMonitor(commands.Object, fixture.Discovery, registry.Object,
            fixture.Master, Mock.Of<ICustomGrpcClientFactory>(), fixture.Operation, fixture.Logger);
        using var cancellation = new CancellationTokenSource();
        var statuses = new IterationStatusMonitor(Mock.Of<ITerminationCheckerService>(), Mock.Of<IIterationFailureEvaluator>(),
            commandMonitor, fixture.Live, cancellation, fixture.Logger, fixture.Service);
        var windowQueue = new WindowedMetricsQueue();
        var cumulativeQueue = new CumulativeMetricsQueue();
        var windowStore = new HistoricalWindowedMetricDataStore(fixture.Logger, fixture.Operation);
        var cumulativeStore = new HistoricalCumulativeMetricDataStore(fixture.Logger, fixture.Operation);
        Func<Task>? close = null, push = null;
        var windows = new Mock<IWindowedMetricsCoordinator>();
        windows.SetupAdd(value => value.OnWindowClosed += It.IsAny<Func<Task>>()).Callback<Func<Task>>(handler => close = handler);
        var cumulative = new Mock<ICumulativeMetricsCoordinator>();
        cumulative.SetupAdd(value => value.OnPushInterval += It.IsAny<Func<Task>>()).Callback<Func<Task>>(handler => push = handler);
        fixture.Factory.Clear();
        using var monitor = new MetricsDataMonitor(fixture.Logger, fixture.Operation, fixture.Factory,
            windowQueue, windowStore, windows.Object, cumulativeQueue, cumulativeStore, cumulative.Object,
            statuses, Mock.Of<IPlanExecutionContext>(), Mock.Of<ICoolingTracker>(), fixture.Master,
            Mock.Of<IClusterConfiguration>(), Mock.Of<ICustomGrpcClientFactory>());
        Assert.True(await monitor.TryRegisterAsync("Main", fixture.Iteration));

        for (var repetition = 0; repetition < 2; repetition++)
        {
            await monitor.RecordSequenceStartedAsync(fixture.Iteration, CancellationToken.None);
            foreach (var request in fixture.Iteration.HttpRequests)
                await fixture.RecordAsync(request.Id, HttpStatusCode.OK, 10);
            await monitor.RecordSequenceFinishedAsync(fixture.Iteration, 30, true, CancellationToken.None);
        }
        Assert.Equal(EntityExecutionStatus.Ongoing, await statuses.GetTerminalStatusAsync(fixture.Iteration));
        commandStatus = CommandExecutionStatus.Completed;
        await push!();
        await close!();

        Assert.True(cumulativeStore.TryGetLatest(fixture.Iteration.Id, out var final));
        Assert.True(final!.IsFinal);
        Assert.Equal("Success", final.ExecutionStatus);
        Assert.Equal(6, final.Throughput!.RequestsCount);
        Assert.Equal(6, final.Throughput.SuccessfulRequestCount);
        Assert.Equal(new long[] { 2, 2, 2 }, final.Pages!.Select(page => page.Throughput!.RequestsCount));
        Assert.Equal(2, final.Sequence!.CompletedCount);
        Assert.True(windowStore.TryGetLatest(fixture.Iteration.Id, out var window));
        Assert.True(window!.IsFinal);
        Assert.Equal(6, window.Throughput!.RequestsCount);
        Assert.Equal(new[] { 2, 2, 2 }, window.Pages!.Select(page => page.Throughput!.RequestsCount));
        Assert.Single(cumulativeStore.IterationIds);
    }

    [Fact]
    public async Task DistributedObservation_ResolvesTheMatchingPageInsteadOfTheFirstRequest()
    {
        using var fixture = new Fixture();
        var worker = Mock.Of<INodeMetadata>(node => node.NodeType == NodeType.Worker && node.NodeName == "worker");
        var workerRequest = Guid.NewGuid();
        var masterRequest = fixture.Iteration.HttpRequests[1];
        var fqdn = "plan/Plan/round/Main/Iteration/Sequence/page/1";
        fixture.Discovery.AddEntityDiscoveryRecord(fqdn, Guid.NewGuid(), fixture.Iteration.Id, masterRequest.Id,
            Mock.Of<INode>(node => node.Metadata == fixture.Master));
        fixture.Discovery.AddEntityDiscoveryRecord(fqdn, Guid.NewGuid(), Guid.NewGuid(), workerRequest,
            Mock.Of<INode>(node => node.Metadata == worker));
        await fixture.RecordAsync(workerRequest, HttpStatusCode.OK, 12);
        await fixture.ReconcileAsync();

        var pages = fixture.Factory.GetPages(fixture.Iteration.Id).Select(page => page.GetCumulativeSnapshot()).ToArray();
        Assert.Equal(new long[] { 0, 1 }, pages.Select(page => page.Throughput!.RequestsCount));
        Assert.Equal(1, fixture.Parent.OfType<ThroughputMetricAggregator>().Single().GetCumulativeData(out _)!.RequestsCount);
        Assert.Equal(12, pages[1].Duration!.TotalTime!.Sum);
        Assert.Empty(pages[0].ResponseCodes!.ResponseSummaries);
        Assert.Null(pages[0].Duration!.TotalTime);
        Assert.Single(pages[1].ResponseCodes!.ResponseSummaries);

        var firstFqdn = "plan/Plan/round/Main/Iteration/Sequence";
        fixture.Discovery.AddEntityDiscoveryRecord(firstFqdn, Guid.NewGuid(), fixture.Iteration.Id, fixture.Iteration.HttpRequests[0].Id,
            Mock.Of<INode>(node => node.Metadata == fixture.Master));
        var workerFirst = Guid.NewGuid();
        fixture.Discovery.AddEntityDiscoveryRecord(firstFqdn, Guid.NewGuid(), Guid.NewGuid(), workerFirst,
            Mock.Of<INode>(node => node.Metadata == worker));
        await fixture.Service.UpdateSequenceMetricsAsync(workerFirst, true, 0, false, CancellationToken.None);
        await fixture.Service.UpdateSequenceMetricsAsync(workerFirst, false, 15, true, CancellationToken.None);
        Assert.Equal(1, fixture.Factory.GetSequence(fixture.Iteration.Id).GetCumulativeData().CompletedCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Service.UpdateSequenceMetricsAsync(workerRequest, true, 0, false, CancellationToken.None).AsTask());

        var secondWorkerRequest = Guid.NewGuid();
        var secondWorker = Mock.Of<INodeMetadata>(node => node.NodeType == NodeType.Worker && node.NodeName == "second-worker");
        fixture.Discovery.AddEntityDiscoveryRecord(fqdn, Guid.NewGuid(), Guid.NewGuid(), secondWorkerRequest,
            Mock.Of<INode>(node => node.Metadata == secondWorker));
        await fixture.RecordAsync(secondWorkerRequest, HttpStatusCode.ServiceUnavailable, 24);
        await fixture.ReconcileAsync();

        var cumulativeHistory = new HistoricalCumulativeMetricDataStore(fixture.Logger, fixture.Operation);
        var hostHistory = new HistoricalHostMetricDataStore();
        var callbacks = new List<Func<Task>>();
        var coordinator = new Mock<ICumulativeMetricsCoordinator>();
        coordinator.SetupAdd(value => value.OnPushInterval += It.IsAny<Func<Task>>())
            .Callback<Func<Task>>(callbacks.Add);
        using var iterationCollector = new CumulativeIterationMetricsCollector(fixture.Iteration, "Main",
            new CumulativeMetricsQueue(), cumulativeHistory, coordinator.Object, fixture.Status.Object, Mock.Of<IPlanExecutionContext>())
        {
            ThroughputAggregator = fixture.Parent.OfType<ThroughputMetricAggregator>().Single(),
            DurationAggregator = fixture.Parent.OfType<DurationMetricAggregator>().Single(),
            ResponseCodeAggregator = fixture.Parent.OfType<ResponseCodeMetricAggregator>().Single(),
            DataTransmissionAggregator = fixture.Parent.OfType<DataTransmissionMetricAggregator>().Single(),
            Pages = fixture.Factory.GetPages(fixture.Iteration.Id),
            AttributionGate = fixture.Factory.GetAttributionGate(fixture.Iteration.Id)
        };
        var host = HostKey.From(new Uri("https://example.com"));
        using var hostCollector = new HostCumulativeMetricsCollector(fixture.HostFactory.GetOrCreate(host),
            new HostCumulativeMetricsQueue(), coordinator.Object, history: hostHistory);
        foreach (var callback in callbacks) await callback();
        var jsonOptions = new Microsoft.AspNetCore.Mvc.JsonOptions();
        jsonOptions.JsonSerializerOptions.PropertyNamingPolicy = null;
        var replay = new MetricsHistoryService(cumulativeHistory,
            new HistoricalWindowedMetricDataStore(fixture.Logger, fixture.Operation), hostHistory,
            Microsoft.Extensions.Options.Options.Create(jsonOptions));
        var iterationReplay = Assert.Single((await replay.GetAsync(new()
        {
            IterationId = fixture.Iteration.Id, Kind = MetricsHistoryKind.Cumulative
        }, default)).Items);
        var hostReplay = Assert.Single((await replay.GetAsync(new()
        {
            Host = host.ToString(), Kind = MetricsHistoryKind.Cumulative
        }, default)).Items);
        Assert.Equal(2, iterationReplay.GetProperty("Throughput").GetProperty("RequestsCount").GetInt64());
        Assert.Equal(2, iterationReplay.GetProperty("Pages")[1].GetProperty("Throughput").GetProperty("RequestsCount").GetInt64());
        Assert.Equal(2, hostReplay.GetProperty("Throughput").GetProperty("RequestsCount").GetInt64());
    }

    [Fact]
    public async Task WindowBoundary_WaitsForBothParentAndPageAttribution()
    {
        using var fixture = new Fixture();
        var requestId = fixture.Iteration.HttpRequests[0].Id;
        var gate = fixture.Factory.GetAttributionGate(fixture.Iteration.Id);
        var parentThroughput = fixture.Parent.OfType<WindowedThroughputAggregator>().Single();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new Mock<IMetricAggregator>();
        blocked.SetupGet(metric => metric.HttpIteration).Returns(fixture.Iteration);
        blocked.As<IThroughputMetricCollector>().Setup(metric => metric.IncreaseConnectionsCount(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token => new ValueTask<bool>(PauseAsync(token)));
        async Task<bool> PauseAsync(CancellationToken token)
        {
            await parentThroughput.IncreaseConnectionsCount(token);
            entered.TrySetResult();
            await release.Task;
            return true;
        }
        IReadOnlyList<IMetricAggregator> attributed = new IMetricAggregator[] { blocked.Object }
            .Concat(fixture.Factory.GetPages(fixture.Iteration.Id)[0].Aggregators).ToArray();
        var factory = new Mock<IMetricAggregatorFactory>();
        factory.Setup(value => value.TryGetForRequest(requestId, out attributed)).Returns(true);
        factory.Setup(value => value.GetAttributionGate(fixture.Iteration.Id)).Returns(gate);
        var service = new MetricsService(fixture.Logger, fixture.Master, fixture.Discovery, fixture.Operation,
            factory.Object, Mock.Of<IClusterConfiguration>(), Mock.Of<ICustomGrpcClientFactory>());
        Func<Task>? close = null;
        var coordinator = new Mock<IWindowedMetricsCoordinator>();
        coordinator.SetupAdd(value => value.OnWindowClosed += It.IsAny<Func<Task>>())
            .Callback<Func<Task>>(handler => close = handler);
        var queue = new WindowedMetricsQueue();
        using var collector = new WindowedIterationMetricsCollector(fixture.Iteration, "Main", queue,
            Mock.Of<IHistoricalWindowedMetricDataStore>(), coordinator.Object, fixture.Status.Object, Mock.Of<IPlanExecutionContext>())
        {
            ThroughputAggregator = parentThroughput,
            Pages = fixture.Factory.GetPages(fixture.Iteration.Id),
            AttributionGate = gate
        };
        var update = service.TryIncreaseConnectionsCountAsync(requestId, CancellationToken.None).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var snapshot = close!();
        try
        {
            Assert.False(snapshot.IsCompleted);
            Assert.False(queue.Reader.TryRead(out _));
        }
        finally { release.TrySetResult(); }
        Assert.True(await update);
        await snapshot;
        Assert.True(queue.Reader.TryRead(out var window));
        Assert.Equal(1, window!.Throughput!.RequestsCount);
        Assert.Equal(new[] { 1, 0 }, window.Pages!.Select(page => page.Throughput!.RequestsCount));
    }

    [Fact]
    public async Task LegacySingleton_KeepsOnlyIterationMetrics()
    {
        using var fixture = new Fixture();
        var first = fixture.Iteration.HttpRequests[0];
        fixture.Iteration.SetHttpRequest(first);
        fixture.Factory.Clear();
        fixture.Live.Clear();
        fixture.Variables.Invocations.Clear();
        fixture.Factory.GetOrCreate(fixture.Iteration, "Main");
        await fixture.RecordAsync(first.Id, HttpStatusCode.OK, 11);
        await fixture.ReconcileAsync();

        Assert.Empty(fixture.Factory.GetPages(fixture.Iteration.Id));
        Assert.Equal(1, fixture.Parent.OfType<ThroughputMetricAggregator>().Single().GetCumulativeData(out _)!.RequestsCount);
        Assert.False(fixture.Live.TryGetLatest(first.Id, out _));
        Assert.True(fixture.Live.TryGetLatest(fixture.Iteration.Id, out var metrics));
        Assert.Equal(4, metrics.Count);
        Assert.All(metrics, metric => Assert.Null(metric.PageId));
        fixture.Variables.Verify(service => service.PutMetricAsync("Main", "Sequence", It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(6));
    }

    [Fact]
    public void LegacySnapshots_OmitNewFieldsAndDeserializeWithoutPages()
    {
        using var cumulative = JsonDocument.Parse(JsonSerializer.Serialize(new CumulativeIterationSnapshot()));
        using var windowed = JsonDocument.Parse(JsonSerializer.Serialize(new WindowedIterationSnapshot()));
        Assert.False(cumulative.RootElement.TryGetProperty("Pages", out _));
        Assert.False(cumulative.RootElement.TryGetProperty("Sequence", out _));
        Assert.False(windowed.RootElement.TryGetProperty("Pages", out _));
        Assert.Null(JsonSerializer.Deserialize<CumulativeIterationSnapshot>("{\"IterationName\":\"Legacy\"}")!.Pages);
        Assert.Null(JsonSerializer.Deserialize<WindowedIterationSnapshot>("{\"WindowSequence\":1}")!.Sequence);
    }

    [Fact]
    public void PageExports_UseSeparateMeasurementsWithoutChangingParentSeries()
    {
        var pageId = Guid.NewGuid();
        var snapshot = new CumulativeIterationSnapshot
        {
            Throughput = new() { RequestsCount = 3 },
            Pages = new[]
            {
                new CumulativePageSnapshot
                {
                    PageId = pageId, PageIndex = 0, PageName = "First page", TargetUrl = "https://example.com/a",
                    Throughput = new() { RequestsCount = 2 }
                }
            },
            Sequence = new() { StartedCount = 2, CompletedCount = 1, InterruptedCount = 1 }
        };
        var lines = InfluxDBLineProtocolConverter.ConvertCumulativeSnapshot(snapshot).Split('\n');
        Assert.Single(lines, line => line.StartsWith("cumulative_requests,") && line.Contains("requests_count=3i"));
        var page = Assert.Single(lines, line => line.StartsWith("cumulative_page_requests,"));
        Assert.Contains($"page_id={pageId},page_index=0,page_name=First\\ page", page);
        Assert.Contains("requests_count=2i", page);
        Assert.Contains(lines, line => line.StartsWith("cumulative_sequences,") && line.Contains("completed_count=1i"));
        Assert.DoesNotContain(lines, line => line.StartsWith("iteration_final_status,"));
    }

    [Theory]
    [InlineData("Server-Timing", ServerTimeFormat.ServerTiming, "Server-Timing", new string[] { "total;dur=80, db;dur=12, cache;dur=3, app;dur=20" }, 80, 12, 3, 20)]
    [InlineData("Server-Timing", ServerTimeFormat.ServerTiming, "Server-Timing", new string[] { "db;dur=12", "cache;dur=3", "app;dur=20" }, 35, 12, 3, 20)]
    [InlineData("server-timing", ServerTimeFormat.ServerTiming, "Server-Timing", new string[] { "DATABASE;dur=7, redis;dur=3, application;dur=11" }, 21, 7, 3, 11)]
    [InlineData("Server-Timing", ServerTimeFormat.Auto, "Server-Timing", new string[] { "total;dur=80, db;dur=12, cache;dur=3, app;dur=20" }, 80, 12, 3, 20)]
    [InlineData("X-Response-Time", ServerTimeFormat.Milliseconds, "X-Response-Time", new string[] { "125.5" }, 125.5, 0, 0, 0)]
    [InlineData("X-Response-Time", ServerTimeFormat.Seconds, "X-Response-Time", new string[] { "0.1255" }, 125.5, 0, 0, 0)]
    [InlineData("X-Response-Time", ServerTimeFormat.Auto, "X-Response-Time", new string[] { "125.5ms" }, 125.5, 0, 0, 0)]
    [InlineData("X-Response-Time", ServerTimeFormat.Auto, "X-Response-Time", new string[] { "0.1255s" }, 125.5, 0, 0, 0)]
    [InlineData("X-Response-Time", ServerTimeFormat.Auto, "X-Response-Time", new string[] { "125.5" }, 125.5, 0, 0, 0)]
    [InlineData(null, ServerTimeFormat.Auto, "Server-Timing", new string[] { "total;dur=80" }, 0, 0, 0, 0)]
    [InlineData("Server-Timing", ServerTimeFormat.Auto, "X-Response-Time", new string[] { "80" }, 0, 0, 0, 0)]
    [InlineData("Server-Timing", ServerTimeFormat.Auto, "Server-Timing", new string[] { }, 0, 0, 0, 0)]
    [InlineData("Server-Timing", ServerTimeFormat.Auto, "Server-Timing", new string[] { "not a duration" }, 0, 0, 0, 0)]
    [InlineData("X-Response-Time", ServerTimeFormat.Auto, "X-Response-Time", new string[] { "0" }, 0, 0, 0, 0)]
    [InlineData("X-Response-Time", ServerTimeFormat.Auto, "X-Response-Time", new string[] { "-10" }, 0, 0, 0, 0)]
    [InlineData("Server-Timing", ServerTimeFormat.ServerTiming, "Server-Timing", new string[] { "total;dur=80, db;dur=12, cache;dur=3, app;dur=20" }, 80, 12, 3, 20, HttpStatusCode.InternalServerError)]
    public async Task HttpClientServerTiming_RecordsConfiguredHeaderForIterationPagesAndHost(
        string? configuredHeader, ServerTimeFormat format, string returnedHeader, string[] headerValues,
        double total, double database, double cache, double application, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        using var fixture = new Fixture();
        using var handler = new SuccessfulResponseHandler(returnedHeader, headerValues, statusCode);
        using var transport = new HttpClient(handler);
        using var client = CreateClient(fixture, transport, configuredHeader, format);
        for (var repetition = 0; repetition < 2; repetition++)
            foreach (var request in fixture.Iteration.HttpRequests)
                Assert.Equal(statusCode, (await client.SendAsync(request)).StatusCode);
        await fixture.ReconcileAsync();

        var parent = fixture.Parent.OfType<DurationMetricAggregator>().Single().GetCumulativeData()!;
        var pages = fixture.Factory.GetPages(fixture.Iteration.Id).Select(page => page.GetCumulativeSnapshot()).ToArray();
        var host = fixture.HostFactory.GetOrCreate(new Uri("https://example.com"))
            .GetCumulativeSnapshot(new HostFailureCounts(statusCode == HttpStatusCode.OK ? 4 : 0,
                statusCode == HttpStatusCode.OK ? 0 : 4));
        Assert.Equal(4, handler.RequestsCount);
        var scopes = new[] { (parent, 4), (pages[0].Duration!, 2), (pages[1].Duration!, 2), (host.Duration, 4) };
        foreach (var (duration, attempts) in scopes)
        {
            var expectedMetrics = new[]
            {
                (duration.ServerTime, total), (duration.ServerTimeDB, database),
                (duration.ServerTimeCache, cache), (duration.ServerTimeApp, application)
            };
            foreach (var (metric, expected) in expectedMetrics)
            {
                Assert.Equal(expected, metric?.Average ?? 0, precision: 6);
                Assert.Equal(expected * attempts, metric?.Sum ?? 0, precision: 6);
            }
        }
    }

    [Fact]
    public async Task HttpClientTransportFailure_DoesNotInventServerTimingOrTimeToFirstByte()
    {
        using var fixture = new Fixture();
        using var transport = new HttpClient(new FailingResponseHandler());
        using var client = CreateClient(fixture, transport, "Server-Timing", ServerTimeFormat.ServerTiming);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(fixture.Iteration.HttpRequests[0]));
        await fixture.ReconcileAsync();

        var parent = fixture.Parent.OfType<DurationMetricAggregator>().Single().GetCumulativeData()!;
        var page = fixture.Factory.GetPages(fixture.Iteration.Id).First().GetCumulativeSnapshot();
        var host = fixture.HostFactory.GetOrCreate(new Uri("https://example.com"))
            .GetCumulativeSnapshot(new HostFailureCounts(0, 1));
        foreach (var duration in new[] { parent, page.Duration!, host.Duration })
        {
            Assert.NotNull(duration.TotalTime);
            Assert.Equal(0, duration.TimeToFirstByte?.Sum ?? 0);
            Assert.Equal(0, duration.ServerTime?.Sum ?? 0);
            Assert.Equal(0, duration.ServerTimeDB?.Sum ?? 0);
            Assert.Equal(0, duration.ServerTimeCache?.Sum ?? 0);
            Assert.Equal(0, duration.ServerTimeApp?.Sum ?? 0);
        }
    }

    private static HttpClientService CreateClient(Fixture fixture, HttpClient transport,
        string? serverTimeHeader = null, ServerTimeFormat serverTimeFormat = ServerTimeFormat.Auto)
    {
        var config = Mock.Of<ILPSHttpClientConfiguration<HttpRequest>>(value =>
            value.PooledConnectionLifetime == TimeSpan.FromMinutes(1) &&
            value.PooledConnectionIdleTimeout == TimeSpan.FromMinutes(1) &&
            value.MaxConnectionsPerServer == 10 && value.Timeout == TimeSpan.FromSeconds(10) &&
            value.ServerTimeHeader == serverTimeHeader && value.ServerTimeFormat == serverTimeFormat);
        var messages = new Mock<IMessageService>();
        messages.Setup(value => value.BuildAsync(It.IsAny<HttpRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpRequest request, string _, CancellationToken _) =>
                (new HttpRequestMessage(new HttpMethod(request.HttpMethod), request.Url.Url), 0L));
        var processing = new Mock<IResponseProcessingService>();
        processing.Setup(value => value.ProcessResponseAsync(It.IsAny<HttpResponseMessage>(), It.IsAny<HttpRequest>(),
                It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<HostKey>(), It.IsAny<CancellationToken>(), It.IsAny<BoundedBodyBuffer>()))
            .ReturnsAsync((HttpResponseMessage response, HttpRequest request, bool _, string _, HostKey _, CancellationToken _, BoundedBodyBuffer _) =>
                (new HttpResponse.SetupCommand
                {
                    HttpRequestId = request.Id, StatusCode = response.StatusCode,
                    StatusMessage = response.ReasonPhrase, IsSuccessStatusCode = response.IsSuccessStatusCode,
                    LocationToResponse = string.Empty
                }, 0d, TimeSpan.FromMilliseconds(1)));
        var client = new HttpClientService(config, fixture.Logger, fixture.Operation,
            Mock.Of<ICacheService<string>>(), Mock.Of<ICacheService<IHttpResponseVariableHolder>>(),
            Mock.Of<ISessionManager>(), messages.Object, fixture.Service, fixture.HostService,
            processing.Object, Mock.Of<IVariableManager>(), Mock.Of<IPlaceholderResolverService>());
        // Replace only the transport; execute the real HTTP client success/catch telemetry paths without network traffic.
        var transportField = typeof(HttpClientService).GetField("httpClient", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((HttpClient)transportField.GetValue(client)!).Dispose();
        transportField.SetValue(client, transport);
        return client;
    }

    private sealed class SuccessfulResponseHandler(string headerName = "Server-Timing",
        string[]? headerValues = null, HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int RequestsCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Options) RequestsCount++;
            request.Options.Set(new HttpRequestOptionsKey<double>("TcpHandshakeTime"), 3);
            var response = new HttpResponseMessage(statusCode) { Content = new StringContent("ok") };
            if (headerValues is { Length: > 0 })
                Assert.True(response.Headers.TryAddWithoutValidation(headerName, headerValues));
            return Task.FromResult(response);
        }
    }

    private sealed class FailingResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => request.Method == HttpMethod.Options
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
                : Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection failed before response headers"));
    }

    private sealed class SnapshotAggregator(Fixture fixture, IMetricShapshot? snapshot)
        : BaseMetricAggregator(fixture.Iteration, fixture.Logger, fixture.Operation, fixture.Live)
    {
        protected override IMetricShapshot Snapshot => snapshot!;
        public override LPSMetricType MetricType => LPSMetricType.Throughput;
    }

    private sealed class UnsupportedSnapshot : IMetricShapshot
    {
        public DateTime TimeStamp => DateTime.UnixEpoch;
        public Action Unsupported { get; } = () => { };
    }

    private sealed class Fixture : IDisposable
    {
        public ILogger Logger { get; } = Mock.Of<ILogger>();
        public IRuntimeOperationIdProvider Operation { get; } = Mock.Of<IRuntimeOperationIdProvider>();
        public Mock<IMetricsVariableService> Variables { get; } = new();
        public Mock<IIterationStatusMonitor> Status { get; } = new();
        public EntityExecutionStatus StatusValue = EntityExecutionStatus.Ongoing;
        public INodeMetadata Master { get; } = Mock.Of<INodeMetadata>(node => node.NodeType == NodeType.Master && node.NodeName == "master");
        public HttpIteration Iteration { get; }
        public MetricAggregatorFactory Factory { get; }
        public LiveMetricDataStore Live { get; }
        public EntityDiscoveryService Discovery { get; }
        public MetricsService Service { get; }
        public HostMetricsAggregatorFactory HostFactory { get; }
        private readonly HostMetricsService _hostService;
        public IHostMetricsService HostService => _hostService;
        public IReadOnlyList<IMetricAggregator> Parent => Factory.GetOrCreate(Iteration, "Main");

        public Fixture(int publishIntervalMs = 3_600_000, bool includeThirdPage = false, Func<int, bool>? errorStatus = null,
            ICollection<FailureRule>? failureRules = null)
        {
            Iteration = new HttpIteration(new HttpIteration.SetupCommand
            {
                Name = "Sequence", Mode = IterationMode.R, RequestCount = 2, FailureRules = failureRules ?? []
            }, Mock.Of<IExpressionEvaluator>(), Logger, Operation);
            var requests = new[]
            {
                new HttpRequest(new HttpRequest.SetupCommand { Name = "First page", Url = new URL("https://example.com/a"), HttpMethod = "GET" }, Logger, Operation),
                new HttpRequest(new HttpRequest.SetupCommand { Url = new URL("https://example.com/b"), HttpMethod = "POST" }, Logger, Operation)
            };
            if (includeThirdPage)
                requests = requests.Append(new HttpRequest(new HttpRequest.SetupCommand
                {
                    Name = "Third page", Url = new URL("https://example.com/c"), HttpMethod = "GET"
                }, Logger, Operation)).ToArray();
            Iteration.SetHttpRequests(requests, "https://example.com");
            var rules = new Mock<IRuleService>();
            rules.Setup(service => service.IsErrorStatusCode(Iteration, "Main", It.IsAny<int>()))
                .Returns<HttpIteration, string, int>((_, _, code) => errorStatus?.Invoke(code) ?? code >= 400);
            Live = new LiveMetricDataStore(Logger, Operation);
            Factory = new MetricAggregatorFactory(Logger, Operation, Variables.Object, Live, rules.Object,
                new LiveMetricsPublishingOptions { PublishIntervalMs = publishIntervalMs });
            Factory.GetOrCreate(Iteration, "Main");
            HostFactory = new HostMetricsAggregatorFactory(new HostWindowedMetricsQueue(),
                Mock.Of<IWindowedMetricsCoordinator>(), new HostCumulativeMetricsQueue(),
                Mock.Of<ICumulativeMetricsCoordinator>(), Factory, Mock.Of<IRuntimeEntityRegistryService>(),
                Status.Object, Live, rulesService: rules.Object);
            Discovery = new EntityDiscoveryService(Master, Logger, Operation);
            foreach (var request in requests)
                Discovery.AddEntityDiscoveryRecord(request.Url.Url, Guid.NewGuid(), Iteration.Id, request.Id,
                    Mock.Of<INode>(node => node.Metadata == Master));
            Service = new MetricsService(Logger, Master, Discovery, Operation, Factory,
                Mock.Of<IClusterConfiguration>(), Mock.Of<ICustomGrpcClientFactory>());
            _hostService = new HostMetricsService(Master, HostFactory, Discovery,
                Mock.Of<IClusterConfiguration>(), Mock.Of<ICustomGrpcClientFactory>());
            Status.Setup(service => service.GetTerminalStatusAsync(Iteration, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => StatusValue);
        }

        public async Task RecordAsync(Guid requestId, HttpStatusCode code, double duration, Uri? target = null)
        {
            Assert.True(await Service.TryIncreaseConnectionsCountAsync(requestId, CancellationToken.None));
            Assert.True(await Service.TryUpdateResponseMetricsAsync(requestId, new HttpResponse.SetupCommand
            {
                StatusCode = code, StatusMessage = code.ToString()
            }, CancellationToken.None));
            Assert.True(await Service.TryUpdateDurationMetricAsync(requestId, DurationMetricType.TotalTime, duration, CancellationToken.None));
            Assert.True(await Service.TryUpdateDataSentAsync(requestId, duration, CancellationToken.None));
            Assert.True(await Service.TryUpdateDataReceivedAsync(requestId, duration * 10, CancellationToken.None));
            Assert.True(await Service.TryDecreaseConnectionsCountAsync(requestId, CancellationToken.None));
            var host = HostKey.From(target ?? new Uri("https://example.com"));
            await _hostService.IncreaseConnectionsCountAsync(host, requestId, CancellationToken.None);
            await _hostService.UpdateResponseAsync(host, requestId, new HttpResponse.SetupCommand { StatusCode = code }, CancellationToken.None);
            await _hostService.DecreaseConnectionsCountAsync(host, CancellationToken.None);
        }

        public async Task ReconcileAsync()
        {
            await Parent.OfType<ResponseCodeMetricAggregator>().Single().FlushAsync(CancellationToken.None);
            await Parent.OfType<ThroughputMetricAggregator>().Single().ReconcileAsync(CancellationToken.None);
            foreach (var page in Factory.GetPages(Iteration.Id)) await page.ReconcileAsync(CancellationToken.None);
        }

        public void Dispose()
        {
            Factory.Dispose();
            HostFactory.Dispose();
        }
    }
}
