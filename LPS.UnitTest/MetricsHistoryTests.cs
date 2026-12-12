using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using Apis.Controllers;
using Apis.Models;
using Apis.Services;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Cumulative;
using LPS.Infrastructure.Monitoring.Hosts;
using LPS.Infrastructure.Monitoring.Windowed;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using DomainLogger = LPS.Domain.Common.Interfaces.ILogger;
using JsonOptions = Microsoft.AspNetCore.Mvc.JsonOptions;

namespace LPS.UnitTest;

public sealed class MetricsHistoryTests
{
    private readonly HistoricalCumulativeMetricDataStore _cumulative =
        new(Mock.Of<DomainLogger>(), Mock.Of<IRuntimeOperationIdProvider>());
    private readonly HistoricalWindowedMetricDataStore _windowed =
        new(Mock.Of<DomainLogger>(), Mock.Of<IRuntimeOperationIdProvider>());
    private readonly HistoricalHostMetricDataStore _hosts = new();
    private readonly Guid _iteration = Guid.NewGuid();
    private readonly HostKey _host = new("https", "example.com", 443);

    private MetricsHistoryService Service() => new(_cumulative, _windowed, _hosts, SerializationOptions());

    private static IOptions<JsonOptions> SerializationOptions()
    {
        var options = new JsonOptions();
        options.JsonSerializerOptions.PropertyNamingPolicy = null;
        return Options.Create(options);
    }

    [Theory]
    [InlineData(false, MetricsHistoryKind.Windowed)]
    [InlineData(false, MetricsHistoryKind.Cumulative)]
    [InlineData(true, MetricsHistoryKind.Windowed)]
    [InlineData(true, MetricsHistoryKind.Cumulative)]
    public async Task History_ReplaysTheSelectedStreamWithoutConsumingIt(bool host, MetricsHistoryKind kind)
    {
        await SeedAsync(3);
        var service = Service();
        var request = new MetricsHistoryRequest { IterationId = host ? null : _iteration, Host = host ? _host.ToString() : null, Kind = kind };

        var first = await service.GetAsync(request, default);
        var second = await service.GetAsync(request, default);

        Assert.Equal(new long[] { 1, 2, 3 }, first.Items.Select(Sequence));
        Assert.Equal(first.Items.Select(Sequence), second.Items.Select(Sequence));
        Assert.Equal(3, first.ThroughSequence);
        Assert.False(first.HasMore);
        Assert.False(first.Truncated);
        Assert.All(first.Items, snapshot => Assert.Equal(300, snapshot.GetProperty("Throughput").GetProperty("RequestsCount").GetInt64()));
    }

    [Fact]
    public async Task History_CapsReplayAndPinsItsCutoffWhileNewSnapshotsArrive()
    {
        await SeedAsync(1100);
        var service = Service();
        var first = await service.GetAsync(new() { IterationId = _iteration }, default);
        Assert.Equal(100, first.Items.Count);
        Assert.Equal(101, first.FromSequence);
        Assert.Equal(1100, first.ThroughSequence);
        Assert.True(first.Truncated);
        Assert.True(first.HasMore);
        await SeedAsync(1101, 1101);

        var sequences = first.Items.Select(Sequence).ToList();
        var page = first;
        while (page.HasMore)
        {
            page = await service.GetAsync(new()
            {
                IterationId = _iteration, HistoryId = first.HistoryId, FromSequence = first.FromSequence,
                ThroughSequence = first.ThroughSequence, AfterSequence = page.NextSequence
            }, default);
            Assert.Equal(1100, page.ThroughSequence);
            sequences.AddRange(page.Items.Select(Sequence));
        }
        Assert.Equal(Enumerable.Range(101, 1000).Select(value => (long)value), sequences);
        var lateBrowser = await service.GetAsync(new() { IterationId = _iteration }, default);
        Assert.Equal(1101, lateBrowser.ThroughSequence);
        Assert.Equal(102, lateBrowser.FromSequence);
    }

    [Fact]
    public async Task History_EnforcesSerializedByteBudgetAndRejectsAnOversizedSnapshot()
    {
        var service = Service();
        for (var index = 1; index <= 12; index++)
            await _windowed.PushAsync(_iteration, new()
            {
                SnapshotSequence = index, IterationId = _iteration, IterationName = new string('x', 100_000)
            });
        var response = await service.GetAsync(new() { IterationId = _iteration }, default);
        Assert.InRange(response.Items.Count, 1, 11);
        Assert.True(response.HasMore);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(response).Length <= MetricsHistoryService.MaxResponseBytes);

        var oversized = Guid.NewGuid();
        await _windowed.PushAsync(oversized, new()
        {
            SnapshotSequence = 1, IterationName = new string('x', MetricsHistoryService.MaxResponseBytes)
        });
        var exception = await Assert.ThrowsAsync<MetricsHistoryException>(() =>
            service.GetAsync(new() { IterationId = oversized }, default));
        Assert.Equal(413, exception.StatusCode);
    }

    [Fact]
    public async Task History_ReportsEvictedDataAndRejectsCursorsFromAnotherProcess()
    {
        var store = new HistoricalHostMetricDataStore(capacity: 2);
        for (var sequence = 1; sequence <= 3; sequence++)
            store.Push(new HostWindowedMetricsSnapshot { HostKey = _host, SnapshotSequence = sequence });
        var service = new MetricsHistoryService(_cumulative, _windowed, store, SerializationOptions());
        var page = await service.GetAsync(new() { Host = _host.ToString() }, default);
        Assert.Equal(new long[] { 2, 3 }, page.Items.Select(Sequence));
        Assert.True(page.Truncated);
        Assert.Empty(store.GetWindowed(new("https", "other.example.com", 443)));
        var exception = await Assert.ThrowsAsync<MetricsHistoryException>(() =>
            service.GetAsync(new() { Host = _host.ToString(), HistoryId = Guid.NewGuid() }, default));
        Assert.Equal(409, exception.StatusCode);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetAsync(new() { Host = _host.ToString() }, cancellation.Token));
    }

    [Theory]
    [InlineData(null, null, 100)]
    [InlineData("https://example.com/path", null, 100)]
    [InlineData("https://user:password@example.com", null, 100)]
    [InlineData("https://example.com", "00000000-0000-0000-0000-000000000001", 100)]
    [InlineData(null, "00000000-0000-0000-0000-000000000001", 101)]
    public void History_ValidatesTargetsAndPageLimits(string? host, string? iterationId, int limit)
    {
        var request = new MetricsHistoryRequest
        {
            Host = host, IterationId = iterationId is null ? null : Guid.Parse(iterationId), Limit = limit
        };
        Assert.False(Validator.TryValidateObject(request, new ValidationContext(request), new List<ValidationResult>(), true));
    }

    [Fact]
    public async Task HttpHistory_ReturnsBoundedPrivatePagesAndAutomaticValidationErrors()
    {
        await SeedAsync(3);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(MetricsHistoryController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.PropertyNamingPolicy = null);
        builder.Services.AddSingleton<IMetricsHistoryService>(Service());
        await using var application = builder.Build();
        application.MapControllers();
        await application.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(application.Urls.Single()) };

        foreach (var query in new[] { "", "?host=https://example.com/path", $"?iterationId={_iteration}&limit=101", $"?iterationId={_iteration}&kind=42" })
        {
            using var invalid = await client.GetAsync("/api/metrics/history" + query);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var response = await client.GetAsync($"/api/metrics/history?iterationId={_iteration}&kind=Windowed");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(3, json.RootElement.GetProperty("Items").GetArrayLength());
        Assert.True(await response.Content.ReadAsByteArrayAsync() is { Length: < MetricsHistoryService.MaxResponseBytes });
        await application.StopAsync();
    }

    private async Task SeedAsync(int last, int first = 1)
    {
        for (var sequence = first; sequence <= last; sequence++)
        {
            await _cumulative.PushAsync(_iteration, new()
            {
                SnapshotSequence = sequence, IterationId = _iteration, Throughput = new() { RequestsCount = 300 }
            });
            await _windowed.PushAsync(_iteration, new()
            {
                SnapshotSequence = sequence, IterationId = _iteration, Throughput = new() { RequestsCount = 300 }
            });
            _hosts.Push(new HostCumulativeMetricsSnapshot
            {
                SnapshotSequence = sequence, HostKey = _host, Throughput = new() { RequestsCount = 300 }
            });
            _hosts.Push(new HostWindowedMetricsSnapshot
            {
                SnapshotSequence = sequence, HostKey = _host, Throughput = new() { RequestsCount = 300 }
            });
        }
    }

    private static long Sequence(JsonElement snapshot) => snapshot.GetProperty("SnapshotSequence").GetInt64();
}
