using System.Text.Json;
using Apis.Models;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Hosts;
using Microsoft.Extensions.Options;
using JsonOptions = Microsoft.AspNetCore.Mvc.JsonOptions;

namespace Apis.Services;

public interface IMetricsHistoryService
{
    Task<MetricsHistoryResponse> GetAsync(MetricsHistoryRequest request, CancellationToken token);
}

public sealed class MetricsHistoryException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class MetricsHistoryService(
    IHistoricalCumulativeMetricDataStore cumulative,
    IHistoricalWindowedMetricDataStore windowed,
    IHistoricalHostMetricDataStore hosts,
    IOptions<JsonOptions> jsonOptions) : IMetricsHistoryService
{
    public const int MaxHistory = 1000;
    public const int MaxResponseBytes = 1024 * 1024;
    private readonly Guid _historyId = Guid.NewGuid();

    public Task<MetricsHistoryResponse> GetAsync(MetricsHistoryRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.HistoryId.HasValue && request.HistoryId != _historyId)
            throw new MetricsHistoryException(StatusCodes.Status409Conflict,
                "The metrics process changed while loading history. Reload history to start again.");

        if (request.IterationId is Guid iterationId)
        {
            if (request.Kind == MetricsHistoryKind.Cumulative)
            {
                cumulative.TryGet(iterationId, out var snapshots);
                return Task.FromResult(BuildPage(snapshots, snapshot => snapshot.SnapshotSequence, request, token));
            }
            windowed.TryGet(iterationId, out var windows);
            return Task.FromResult(BuildPage(windows, snapshot => snapshot.SnapshotSequence, request, token));
        }

        var host = HostKey.From(new Uri(request.Host!, UriKind.Absolute));
        return Task.FromResult(request.Kind == MetricsHistoryKind.Cumulative
            ? BuildPage(hosts.GetCumulative(host), snapshot => snapshot.SnapshotSequence, request, token)
            : BuildPage(hosts.GetWindowed(host), snapshot => snapshot.SnapshotSequence, request, token));
    }

    private MetricsHistoryResponse BuildPage<T>(IReadOnlyList<T> snapshots, Func<T, long> sequence,
        MetricsHistoryRequest request, CancellationToken token)
    {
        var through = request.ThroughSequence ?? (snapshots.Count > 0 ? sequence(snapshots[^1]) : 0);
        var retained = snapshots.Where(snapshot => sequence(snapshot) <= through).TakeLast(MaxHistory).ToArray();
        var firstAvailable = retained.Length > 0 ? sequence(retained[0]) : through + 1;
        var from = Math.Max(request.FromSequence ?? firstAvailable, firstAvailable);
        var truncated = request.FromSequence.HasValue
            ? firstAvailable > request.FromSequence.Value
            : firstAvailable > 1;
        var items = new List<JsonElement>();
        var next = request.AfterSequence;
        var hasMore = false;
        // Reserve room for the response envelope, commas, and pagination metadata.
        var remainingBytes = MaxResponseBytes - 4096;
        foreach (var snapshot in retained)
        {
            token.ThrowIfCancellationRequested();
            var id = sequence(snapshot);
            if (id < from || id <= request.AfterSequence) continue;
            if (items.Count >= request.Limit)
            {
                hasMore = true;
                break;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, jsonOptions.Value.JsonSerializerOptions);
            if (bytes.Length + 1 > remainingBytes)
            {
                if (items.Count == 0)
                    throw new MetricsHistoryException(StatusCodes.Status413PayloadTooLarge,
                        "A metric snapshot exceeds the 1 MiB history response limit. Live metrics remain available.");
                hasMore = true;
                break;
            }
            remainingBytes -= bytes.Length + 1;
            items.Add(JsonSerializer.Deserialize<JsonElement>(bytes));
            next = id;
        }
        return new(_historyId, items, from, through, next, hasMore, truncated);
    }
}
