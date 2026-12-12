using LPS.Common.Interfaces;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Interfaces;
using LPS.Domain;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Metrics;
using LPS.UI.Common.DTOs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using LPS.Infrastructure.Entity;

namespace LPS.UI.Core.Services
{

    public sealed class MetricsUiService : IMetricsUiService
    {
        private readonly ILiveMetricDataStore _store;
        private readonly IIterationStatusMonitor _status;
        private readonly IRuntimeOperationIdProvider _op;
        private readonly ILogger _logger;
        private readonly IMetricAggregatorFactory _factory;
        IRuntimeEntityRegistryService _runtimeEntityRegistryService;

        public MetricsUiService(
            ILiveMetricDataStore metricDataStore,
            IIterationStatusMonitor iterationStatusMonitor,
            IRuntimeEntityRegistryService runtimeEntityRegistryService,
            IRuntimeOperationIdProvider runtimeOperationIdProvider,
            ILogger logger,
            IMetricAggregatorFactory metricAggregatorFactory)
        {
            _store = metricDataStore ?? throw new ArgumentNullException(nameof(metricDataStore));
            _status = iterationStatusMonitor ?? throw new ArgumentNullException(nameof(iterationStatusMonitor));
            _runtimeEntityRegistryService = runtimeEntityRegistryService?? throw new ArgumentNullException(nameof(runtimeEntityRegistryService));
            _op = runtimeOperationIdProvider ?? throw new ArgumentNullException(nameof(runtimeOperationIdProvider));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _factory = metricAggregatorFactory ?? throw new ArgumentNullException(nameof(metricAggregatorFactory));
        }

        public Task<IReadOnlyList<MetricDataDto>> LatestForIterationAsync(Guid iterationId, CancellationToken token = default) =>
            QueryAsync(new MetricsQuery(IterationId: iterationId), token);

        public Task<IReadOnlyList<MetricDataDto>> LatestForRoundAsync(string roundName, CancellationToken token = default) =>
            QueryAsync(new MetricsQuery(RoundName: roundName), token);

        public Task<IReadOnlyList<MetricDataDto>> LatestByMetricTypeAsync(LPSMetricType metricType, CancellationToken token = default) =>
            QueryAsync(new MetricsQuery(MetricType: metricType), token);

        public async Task<IReadOnlyList<MetricDataDto>> QueryAsync(MetricsQuery q, CancellationToken token = default)
        {
            var results = new List<MetricDataDto>();

            // Iterate only the requested iteration if provided; otherwise, go over all
            IEnumerable<HttpIteration> iterations = _runtimeEntityRegistryService.Query<HttpIteration>();
            if (q.IterationId is Guid idFilter)
                iterations = iterations.Where(i => i.Id == idFilter);

            foreach (var iteration in iterations)
            {
                // Get latest-per-type snapshots for this iteration (0–N items)
                if (!_store.TryGetLatest(iteration.Id, out var latestList) || latestList.Count == 0)
                    continue;

                // Extract typed latest snapshots (if present)
                var respCode = latestList.OfType<ResponseCodeMetricSnapshot>().FirstOrDefault();
                var duration = latestList.OfType<DurationMetricSnapshot>().FirstOrDefault();
                var throughput = latestList.OfType<ThroughputMetricSnapshot>().FirstOrDefault();
                var dataTx = latestList.OfType<DataTransmissionMetricSnapshot>().FirstOrDefault();

                // If the caller asked to filter by RoundName, do it using any available snapshot
                if (!string.IsNullOrWhiteSpace(q.RoundName))
                {
                    HttpMetricSnapshot? anyForRound =
                        respCode as HttpMetricSnapshot
                        ?? duration as HttpMetricSnapshot
                        ?? throughput as HttpMetricSnapshot
                        ?? dataTx as HttpMetricSnapshot;

                    if (anyForRound is null)
                        continue;

                    if (!string.Equals(anyForRound.RoundName, q.RoundName, StringComparison.OrdinalIgnoreCase))
                        continue; // round doesn't match → skip
                }

                // If caller asked for a specific metric type, null-out others
                if (q.MetricType is LPSMetricType only)
                {
                    if (only != LPSMetricType.ResponseCode) respCode = null;
                    if (only != LPSMetricType.Time) duration = null;
                    if (only != LPSMetricType.Throughput) throughput = null;
                    if (only != LPSMetricType.DataTransmission) dataTx = null;
                }

                // If we have no snapshots left after filtering, skip this iteration
                if (respCode is null && duration is null && throughput is null && dataTx is null)
                    continue;

                // Use any available snapshot to fill common fields; otherwise fall back to iteration metadata
                HttpMetricSnapshot? any =
                    respCode as HttpMetricSnapshot
                    ?? duration as HttpMetricSnapshot
                    ?? throughput as HttpMetricSnapshot
                    ?? dataTx as HttpMetricSnapshot;

                var status = (await _status.GetTerminalStatusAsync(iteration)).ToString();

                var dto = new MetricDataDto
                {
                    ExecutionStatus = status,
                    Pages = iteration.IsRequestSequence
                        ? iteration.HttpRequests.Select((request, index) => BuildPage(request, index, q.MetricType)).ToArray()
                        : null,
                    Sequence = iteration.IsRequestSequence && _factory.TryGet(iteration.Id, out _)
                        ? _factory.GetSequence(iteration.Id).GetCumulativeData() : null,
                    TimeStamp = any?.TimeStamp ?? DateTime.UtcNow,
                    RoundName = any?.RoundName ?? string.Empty,
                    IterationId = any?.IterationId ?? iteration.Id,
                    IterationName = any?.IterationName ?? iteration.Name,
                    URL = any?.URL ?? iteration.HttpRequest?.Url?.Url ?? string.Empty,
                    HttpMethod = any?.HttpMethod ?? iteration.HttpRequest?.HttpMethod ?? string.Empty,
                    HttpVersion = any?.HttpVersion ?? iteration.HttpRequest?.HttpVersion ?? string.Empty,
                    Endpoint = $"{any?.IterationName ?? iteration.Name} {any?.URL ?? iteration.HttpRequest?.Url?.Url} HTTP/{any?.HttpVersion ?? iteration.HttpRequest?.HttpVersion}",

                    ResponseBreakDownMetrics = respCode,
                    TimeMetrics = duration,
                    ConnectionMetrics = throughput,
                    DataTransmissionMetrics = dataTx
                };

                results.Add(dto);
            }

            return results;
        }

        private PageMetricDataDto BuildPage(HttpRequest request, int index, LPSMetricType? metricType)
        {
            _store.TryGetLatest(request.Id, out var snapshots);
            var filtered = snapshots.Where(snapshot => !metricType.HasValue || snapshot.MetricType == metricType.Value).ToArray();
            return new PageMetricDataDto
            {
                PageId = request.Id,
                PageIndex = index,
                PageName = string.IsNullOrWhiteSpace(request.Name) ? $"Page {index + 1}" : request.Name,
                TargetUrl = request.Url.Url,
                HttpMethod = request.HttpMethod,
                HttpVersion = request.HttpVersion,
                ResponseBreakDownMetrics = filtered.OfType<ResponseCodeMetricSnapshot>().FirstOrDefault(),
                TimeMetrics = filtered.OfType<DurationMetricSnapshot>().FirstOrDefault(),
                ConnectionMetrics = filtered.OfType<ThroughputMetricSnapshot>().FirstOrDefault(),
                DataTransmissionMetrics = filtered.OfType<DataTransmissionMetricSnapshot>().FirstOrDefault()
            };
        }
    
    }

}
