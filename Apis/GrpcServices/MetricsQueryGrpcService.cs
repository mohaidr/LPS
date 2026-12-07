using Grpc.Core;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Metrics;
using LPS.Infrastructure.Monitoring.MetricsServices;
using LPS.Protos.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LPS.Infrastructure.Monitoring.GRPCServices
{
    /// <summary>
    /// gRPC service that reads metrics from the in-memory ILiveMetricDataStore (not from aggregators).
    /// It returns the latest snapshot per iteration/metric-type that matches the provided filters.
    /// </summary>
    public class MetricsQueryGrpcService : Protos.Shared.MetricsQueryService.MetricsQueryServiceBase
    {
        private readonly ILiveMetricDataStore _metricDataStore;
        private readonly CancellationTokenSource _cts;

        public MetricsQueryGrpcService(ILiveMetricDataStore metricDataStore, CancellationTokenSource cts)
        {
            _metricDataStore = metricDataStore ?? throw new ArgumentNullException(nameof(metricDataStore));
            _cts = cts ?? throw new ArgumentNullException(nameof(cts));
        }

        private static HttpMetricMetadata BuildMetadata(HttpMetricSnapshot s) => new()
        {
            RoundName = s.RoundName,
            IterationId = s.IterationId.ToString(),
            IterationName = s.IterationName,
            HttpMethod = s.HttpMethod,
            Url = s.URL,
            HttpVersion = s.HttpVersion,
            PageId = s.PageId?.ToString() ?? string.Empty
        };

        /// <summary>
        /// Helper to build TimingMetricStats from a MetricTime object
        /// </summary>
        private static TimingMetricStats BuildTimingStats(DurationMetricSnapshot.LatencyMetric m) => new()
        {
            Sum = m.Sum,
            Average = m.Average,
            Min = m.Min,
            Max = m.Max,
            P50 = m.P50,
            P90 = m.P90,
            P95 = m.P95,
            P99 = m.P99
        };

        public override Task<DurationMetricSearchResponse> GetDurationMetrics(MetricRequest request, ServerCallContext context)
        {
            var snapshots = FilterLatestSnapshots<DurationMetricSnapshot>(request, MetricTypesFor<DurationMetricSnapshot>());
            var response = new DurationMetricSearchResponse();

            foreach (var s in snapshots)
            {
                response.Responses.Add(new DurationMetricResponse
                {
                    Metadata = BuildMetadata(s),
                    TotalTime = BuildTimingStats(s.TotalTime),
                    TimeToFirstByte = BuildTimingStats(s.TimeToFirstByte),
                    WaitingTime = BuildTimingStats(s.WaitingTime),
                    TcpHandshakeTime = BuildTimingStats(s.TCPHandshakeTime),
                    TlsHandshakeTime = BuildTimingStats(s.SSLHandshakeTime),
                    SendingTime = BuildTimingStats(s.SendingTime),
                    ReceivingTime = BuildTimingStats(s.ReceivingTime),
                    ServerTime = BuildTimingStats(s.ServerTime),
                    ServerTimeDB = BuildTimingStats(s.DBServerTime),
                    ServerTimeCache = BuildTimingStats(s.ServerCacheTime),
                    ServerTimeApp = BuildTimingStats(s.ServerAppTime)
                });
            }

            return Task.FromResult(response);
        }

        public override Task<DataTransmissionMetricSearchResponse> GetDataTransmissionMetrics(MetricRequest request, ServerCallContext context)
        {
            var snapshots = FilterLatestSnapshots<DataTransmissionMetricSnapshot>(request, MetricTypesFor<DataTransmissionMetricSnapshot>());
            var response = new DataTransmissionMetricSearchResponse();

            foreach (var s in snapshots)
            {
                response.Responses.Add(new DataTransmissionMetricResponse
                {
                    Metadata = BuildMetadata(s),
                    TotalDataTransmissionTimeInMilliseconds = s.TimeElpased,
                    DataSent = s.DataSent,
                    DataReceived = s.DataReceived,
                    AverageDataSent = s.AverageDataSent,
                    AverageDataReceived = s.AverageDataReceived,
                    UpstreamThroughputBps = s.UpstreamThroughputBps,
                    DownstreamThroughputBps = s.DownstreamThroughputBps,
                    ThroughputBps = s.ThroughputBps
                });
            }

            return Task.FromResult(response);
        }

        public override Task<ThroughputMetricSearchResponse> GetThroughputMetrics(MetricRequest request, ServerCallContext context)
        {
            var snapshots = FilterLatestSnapshots<ThroughputMetricSnapshot>(request, MetricTypesFor<ThroughputMetricSnapshot>());
            var response = new ThroughputMetricSearchResponse();

            foreach (var s in snapshots)
            {
                response.Responses.Add(new ThroughputMetricResponse
                {
                    Metadata = BuildMetadata(s),
                    TotalDataTransmissionTimeInMilliseconds = s.TimeElapsed,
                    RequestsCount = s.RequestsCount,
                    MaxConcurrentRequests = s.MaxConcurrentRequests,
                    CurrentActiveRequests = s.CurrentActiveRequests,
                    SuccessfulRequestCount = s.SuccessfulRequestCount,
                    FailedRequestsCount = s.FailedRequestsCount,
                    SkippedRequestsCount = s.SkippedRequestsCount,
                    ErrorRate = s.ErrorRate,
                    RequestsRate = new Protos.Shared.RequestsRate
                    {
                        Every = s.RequestsRate.Every ?? string.Empty,
                        Value = s.RequestsRate.Value
                    },
                    RequestsRatePerCoolDownPeriod = new Protos.Shared.RequestsRate
                    {
                        Every = s.RequestsRatePerCoolDownPeriod.Every ?? string.Empty,
                        Value = s.RequestsRatePerCoolDownPeriod.Value
                    }
                });
            }

            return Task.FromResult(response);
        }

        public override Task<ResponseCodeMetricSearchResponse> GetResponseCodeMetrics(MetricRequest request, ServerCallContext context)
        {
            var snapshots = FilterLatestSnapshots<ResponseCodeMetricSnapshot>(request, MetricTypesFor<ResponseCodeMetricSnapshot>());
            var response = new ResponseCodeMetricSearchResponse();

            foreach (var s in snapshots)
            {
                var resp = new ResponseCodeMetricResponse
                {
                    Metadata = BuildMetadata(s)
                };

                foreach (var summary in s.ResponseSummaries)
                {
                    resp.Summaries.Add(new Protos.Shared.HttpResponseSummary
                    {
                        HttpStatusCode = summary.HttpStatusCode.ToString(),
                        HttpStatusReason = summary.HttpStatusReason,
                        Count = summary.Count
                    });
                }

                response.Responses.Add(resp);
            }

            return Task.FromResult(response);
        }

        /// <summary>
        /// Enumerate all iterations from the data store and return the latest snapshot per iteration
        /// for the given metric type(s) that matches the filters in the request.
        /// </summary>
        private List<TSnapshot> FilterLatestSnapshots<TSnapshot>(MetricRequest request, IEnumerable<LPSMetricType> metricTypes)
            where TSnapshot : HttpMetricSnapshot
        {
            var results = new List<TSnapshot>();

            foreach (var iteration in _metricDataStore.Iterations)
            {
                if (_cts.IsCancellationRequested) break;

                TSnapshot? snapshot = null;

                // Try all candidate metric types for this snapshot kind (handles enum naming differences like Duration/ResponseTime).
                foreach (var mt in metricTypes)
                {
                    var metricId = string.IsNullOrEmpty(request.PageId) ? iteration.Id :
                        Guid.TryParse(request.PageId, out var pageId) && iteration.IsRequestSequence &&
                        iteration.HttpRequests.Any(page => page.Id == pageId) ? pageId : Guid.Empty;
                    if (_metricDataStore.TryGetLatest<TSnapshot>(metricId, mt, out var s) && s != null)
                    {
                        snapshot = s;
                        break;
                    }
                }

                if (snapshot != null && Matches(request, snapshot))
                {
                    results.Add(snapshot);
                }
            }

            return results;
        }

        /// <summary>
        /// Map snapshot type to metric-type enums we should try in the store.
        /// This keeps things robust if your enum naming differs (e.g., Duration vs ResponseTime).
        /// </summary>
        private static IEnumerable<LPSMetricType> MetricTypesFor<TSnapshot>() where TSnapshot : HttpMetricSnapshot
        {
            if (typeof(TSnapshot) == typeof(ResponseCodeMetricSnapshot))
                return new[] { LPSMetricType.ResponseCode };

            if (typeof(TSnapshot) == typeof(ThroughputMetricSnapshot))
                return new[] { LPSMetricType.Throughput };

            if (typeof(TSnapshot) == typeof(DataTransmissionMetricSnapshot))
                return new[] { LPSMetricType.DataTransmission };

            if (typeof(TSnapshot) == typeof(DurationMetricSnapshot))
                return new[] { LPSMetricType.Time };

            // Fallback: try the enum name of the type (unlikely to help, but harmless)
            return Array.Empty<LPSMetricType>();
        }

        /// <summary>
        /// Apply the same filtering logic that was used against aggregator snapshots.
        /// </summary>
        private static bool Matches(MetricRequest request, HttpMetricSnapshot d)
        {
            var checks = new List<bool>();

            if (!string.IsNullOrEmpty(request.FullyQualifiedName))
                checks.Add(request.FullyQualifiedName.EndsWith($"/round/{d.RoundName}/iteration/{d.IterationName}", StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrEmpty(request.RoundName))
                checks.Add(d.RoundName == request.RoundName);

            if (!string.IsNullOrEmpty(request.IterationId))
                checks.Add(d.IterationId.ToString() == request.IterationId);
            if (!string.IsNullOrEmpty(request.PageId))
                checks.Add(d.PageId?.ToString() == request.PageId);

            if (!string.IsNullOrEmpty(request.IterationName))
                checks.Add(d.IterationName == request.IterationName);

            if (!string.IsNullOrEmpty(request.HttpMethod))
                checks.Add(d.HttpMethod == request.HttpMethod);

            if (!string.IsNullOrEmpty(request.HttpVersion))
                checks.Add(d.HttpVersion == request.HttpVersion);

            if (!string.IsNullOrEmpty(request.Hostname) && Uri.TryCreate(d.URL, UriKind.Absolute, out var uriHost))
                checks.Add(uriHost.Host == request.Hostname);

            if (!string.IsNullOrEmpty(request.Path) && Uri.TryCreate(d.URL, UriKind.Absolute, out var uriPath))
                checks.Add(uriPath.AbsolutePath == request.Path);

            if (checks.Count == 0)
                return request.Mode == FilterMode.Or ? false : true;

            return request.Mode == FilterMode.Or ? checks.Any(x => x) : checks.All(x => x);
        }
    }
}
