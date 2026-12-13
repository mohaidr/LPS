using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.GRPCClients;
using LPS.Infrastructure.GRPCClients.Factory;
using LPS.Infrastructure.Nodes;
using LPS.Infrastructure.Monitoring.Metrics;
using LPS.Protos.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LPS.Infrastructure.Monitoring
{
    /// <summary>
    /// Fetches metric values through gRPC and prefers local aggregators for current response counts.
    /// Centralized implementation to eliminate code duplication across evaluators.
    /// </summary>
    public class MetricFetcher : IMetricFetcher
    {
        private readonly ICustomGrpcClientFactory _grpcClientFactory;
        private readonly IClusterConfiguration _clusterConfig;
        private readonly IMetricAggregatorFactory _metricAggregatorFactory;

        public MetricFetcher(
            ICustomGrpcClientFactory grpcClientFactory,
            IClusterConfiguration clusterConfig,
            IMetricAggregatorFactory metricAggregatorFactory)
        {
            _grpcClientFactory = grpcClientFactory ?? throw new ArgumentNullException(nameof(grpcClientFactory));
            _clusterConfig = clusterConfig ?? throw new ArgumentNullException(nameof(clusterConfig));
            _metricAggregatorFactory = metricAggregatorFactory ?? throw new ArgumentNullException(nameof(metricAggregatorFactory));
        }

        public async Task<IReadOnlyCollection<(string HttpStatusCode, long Count)>> GetResponseSummariesAsync(
            Guid iterationId, string fqdn, CancellationToken token)
        {
            if (_metricAggregatorFactory.TryGet(iterationId, out var aggregators))
            {
                var responses = aggregators.OfType<ResponseCodeMetricAggregator>().Single().GetCumulativeData()
                    ?? throw new InvalidOperationException($"Response metrics are unavailable for iteration '{iterationId}'.");
                return responses.ResponseSummaries
                    .Select(summary => (summary.HttpStatusCode.ToString(), summary.Count)).ToArray();
            }

            var grpcClient = _grpcClientFactory.GetClient<GrpcMetricsQueryServiceClient>(_clusterConfig.MasterNodeIP);
            var respCodes = await grpcClient.GetResponseCodesAsync(fqdn, token);
            return respCodes?.Responses?.SingleOrDefault()?.Summaries
                .Select(summary => (summary.HttpStatusCode, (long)summary.Count)).ToArray()
                ?? Array.Empty<(string HttpStatusCode, long Count)>();
        }

        /// <summary>
        /// Gets the current value of a metric by name.
        /// For ErrorRate, uses default filter (>= 400).
        /// </summary>
        public Task<double> GetMetricValueAsync(string fqdn, string metricName, CancellationToken token)
        {
            return GetMetricValueAsync(fqdn, metricName, null, token);
        }

        /// <summary>
        /// Gets the current value of a metric by name with optional status code filter.
        /// </summary>
        public async Task<double> GetMetricValueAsync(string fqdn, string metricName, string errorStatusCodes, CancellationToken token)
        {
            var grpcClient = _grpcClientFactory.GetClient<GrpcMetricsQueryServiceClient>(_clusterConfig.MasterNodeIP);

            // Parse nested metrics like "TotalTime.P90" or "TTFB.Average"
            var parts = metricName.Split('.');
            var baseName = parts[0].ToLower();
            var aggregation = parts.Length > 1 ? parts[1].ToLower() : null;

            return baseName switch
            {
                "errorrate" => await GetErrorRateAsync(grpcClient, fqdn, errorStatusCodes, token),

                // SkipRatio metric: skipped / total_attempted where total_attempted = executed + skipped
                "skipratio" or "skippedratio" or "skippedrequestsratio" => await GetSkipRatioAsync(grpcClient, fqdn, token),

                // SkippedRequestsCount metric: absolute number of skipped requests
                "skippedrequestscount" or "skippedcount" => await GetSkippedRequestsCountAsync(grpcClient, fqdn, token),

                // TotalTime metrics
                "totaltime" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.TotalTime, aggregation, token),

                // TimeToFirstByte metrics
                "ttfb" or "timetofirstbyte" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.TimeToFirstByte, aggregation, token),

                // WaitingTime metrics (Server processing time: TTFB - TCP - TLS)
                "waitingtime" or "waiting" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.WaitingTime, aggregation, token),

                // TCPHandshake metrics
                "tcphandshake" or "tcp" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.TCPHandshake, aggregation, token),

                // TLSHandshake metrics
                "tlshandshake" or "tls" or "ssl" or "sslhandshake" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.TLSHandshake, aggregation, token),

                // SendingTime (upload) metrics
                "sendingtime" or "sending" or "upload" or "upstream" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.SendingTime, aggregation, token),

                // ReceivingTime (download) metrics
                "receivingtime" or "receiving" or "download" or "downstream" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.ReceivingTime, aggregation, token),

                // ServerTime metrics (from Server-Timing header)
                "servertime" or "server" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.ServerTime, aggregation, token),

                // ServerTimeDB (database time from Server-Timing header)
                "servertimedb" or "db" or "database" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.ServerTimeDB, aggregation, token),

                // ServerTimeCache (cache time from Server-Timing header)
                "servertimecache" or "cache" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.ServerTimeCache, aggregation, token),

                // ServerTimeApp (application time from Server-Timing header)
                "servertimeapp" or "app" or "application" => await GetTimingMetricAsync(grpcClient, fqdn, TimingMetricType.ServerTimeApp, aggregation, token),

                // Throughput metrics
                "throughput" or "rps" or "requestspersecond" => await GetThroughputMetricAsync(grpcClient, fqdn, token),

                _ => throw new ArgumentException(
                    $"Unknown metric: {metricName}. " +
                    $"Supported metrics: ErrorRate, SkipRatio, SkippedRequestsCount, Throughput (RPS), TotalTime, TTFB, WaitingTime, TCPHandshake, TLSHandshake, SendingTime, ReceivingTime, " +
                    $"ServerTime, ServerTimeDB, ServerTimeCache, ServerTimeApp. " +
                    $"Add aggregation for timing metrics: .P50, .P90, .P95, .P99, .Average, .Min, .Max. " +
                    $"Use 'ErrorRate > 0' with 'errorStatusCodes' for status code checks.")
            };
        }

        private enum TimingMetricType
        {
            TotalTime,
            TimeToFirstByte,
            WaitingTime,
            TCPHandshake,
            TLSHandshake,
            SendingTime,
            ReceivingTime,
            ServerTime,
            ServerTimeDB,
            ServerTimeCache,
            ServerTimeApp
        }

        private async Task<double> GetTimingMetricAsync(
            GrpcMetricsQueryServiceClient grpcClient,
            string fqdn,
            TimingMetricType metricType,
            string aggregation,
            CancellationToken token)
        {
            var durations = await grpcClient.GetDurationAsync(fqdn, token);
            var duration = durations?.Responses?.SingleOrDefault();

            if (duration == null)
                return 0;

            // Get the appropriate TimingMetricStats based on metric type
            var stats = metricType switch
            {
                TimingMetricType.TotalTime => duration.TotalTime,
                TimingMetricType.TimeToFirstByte => duration.TimeToFirstByte,
                TimingMetricType.WaitingTime => duration.WaitingTime,
                TimingMetricType.TCPHandshake => duration.TcpHandshakeTime,
                TimingMetricType.TLSHandshake => duration.TlsHandshakeTime,
                TimingMetricType.SendingTime => duration.SendingTime,
                TimingMetricType.ReceivingTime => duration.ReceivingTime,
                TimingMetricType.ServerTime => duration.ServerTime,
                TimingMetricType.ServerTimeDB => duration.ServerTimeDB,
                TimingMetricType.ServerTimeCache => duration.ServerTimeCache,
                TimingMetricType.ServerTimeApp => duration.ServerTimeApp,
                _ => null
            };

            // Use the stats object to get the metric value
            if (stats != null)
            {
                return GetValueFromStats(stats, aggregation ?? "average");
            }

            return 0;
        }

        /// <summary>
        /// Extracts a specific aggregation value from TimingMetricStats
        /// </summary>
        private static double GetValueFromStats(TimingMetricStats stats, string aggregation)
        {
            return aggregation.ToLower() switch
            {
                "p50" => stats.P50,
                "p90" => stats.P90,
                "p95" => stats.P95,
                "p99" => stats.P99,
                "avg" or "average" => stats.Average,
                "min" => stats.Min,
                "max" => stats.Max,
                "sum" => stats.Sum,
                _ => stats.Average // Default to average
            };
        }

        private async Task<double> GetErrorRateAsync(
            GrpcMetricsQueryServiceClient grpcClient,
            string fqdn,
            string errorStatusCodes,
            CancellationToken token)
        {
            // Always calculate from response codes to apply the filter
            var respCodes = await grpcClient.GetResponseCodesAsync(fqdn, token);
            var respSummaries = respCodes?.Responses?.SingleOrDefault()?.Summaries;

            if (respSummaries == null || respSummaries.Count == 0)
                return 0;

            // Parse the error status codes filter
            // Default: ">= 400" (all client and server errors)
            var filterExpression = string.IsNullOrWhiteSpace(errorStatusCodes) ? ">= 400" : errorStatusCodes;
            
            // Parse the filter - we prepend "StatusCode " to make it a valid metric expression
            var (_, op, threshold, thresholdMax) = MetricParser.Parse($"StatusCode {filterExpression}");

            int total = 0, errors = 0;

            foreach (var s in respSummaries)
            {
                int count = s.Count;
                total += count;

                // Parse status code - can be numeric string ("401") or enum name ("Unauthorized")
                int codeInt = ParseHttpStatusCode(s.HttpStatusCode);
                
                // Check if this status code matches the error filter
                if (RuleService.EvaluateCondition(codeInt, op, threshold, thresholdMax))
                {
                    errors += count;
                }
            }

            return total > 0 ? (double)errors / total : 0;
        }

        private async Task<double> GetThroughputMetricAsync(
            GrpcMetricsQueryServiceClient grpcClient,
            string fqdn,
            CancellationToken token)
        {
            var throughput = await grpcClient.GetThroughputAsync(fqdn, token);
            var response = throughput?.Responses?.SingleOrDefault();

            if (response == null)
                return 0;

            return response.RequestsRate?.Value ?? 0;
        }

        private async Task<double> GetSkipRatioAsync(
            GrpcMetricsQueryServiceClient grpcClient,
            string fqdn,
            CancellationToken token)
        {
            var throughput = await grpcClient.GetThroughputAsync(fqdn, token);
            var response = throughput?.Responses?.SingleOrDefault();

            if (response == null)
                return 0;

            var skipped = response.SkippedRequestsCount;
            var totalAttempted = response.RequestsCount + skipped;

            if (totalAttempted <= 0)
                return 0;

            return (double)skipped / totalAttempted;
        }

        private async Task<double> GetSkippedRequestsCountAsync(
            GrpcMetricsQueryServiceClient grpcClient,
            string fqdn,
            CancellationToken token)
        {
            var throughput = await grpcClient.GetThroughputAsync(fqdn, token);
            var response = throughput?.Responses?.SingleOrDefault();

            if (response == null)
                return 0;

            return response.SkippedRequestsCount;
        }

        /// <summary>
        /// Parses an HTTP status code from string format.
        /// Handles both numeric strings ("401") and enum names ("Unauthorized").
        /// </summary>
        private static int ParseHttpStatusCode(string statusCode)
        {
            if (string.IsNullOrWhiteSpace(statusCode))
                return 0;

            // Try parsing as integer first (e.g., "401")
            if (int.TryParse(statusCode, out var codeInt))
                return codeInt;

            // Try parsing as HttpStatusCode enum name (e.g., "Unauthorized" -> 401)
            if (Enum.TryParse<System.Net.HttpStatusCode>(statusCode, true, out var enumValue))
                return (int)enumValue;

            return 0;
        }
    }
}
