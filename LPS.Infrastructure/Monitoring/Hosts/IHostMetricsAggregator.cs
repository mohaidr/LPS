#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Infrastructure.Monitoring.Metrics;

namespace LPS.Infrastructure.Monitoring.Hosts
{
    public interface IHostMetricsAggregator
    {
        HostKey HostKey { get; }

        ValueTask IncreaseConnectionsCountAsync(CancellationToken token);
        ValueTask DecreaseConnectionsCountAsync(CancellationToken token);
        ValueTask IncreaseSkippedRequestsCountAsync(CancellationToken token);
        ValueTask UpdateResponseAsync(HttpResponse.SetupCommand response, CancellationToken token);
        void RecordRuleResult(bool failed);
        ValueTask UpdateDurationAsync(DurationMetricType metricType, double valueMs, CancellationToken token);
        ValueTask UpdateDataSentAsync(double totalBytes, CancellationToken token);
        ValueTask UpdateDataReceivedAsync(double totalBytes, CancellationToken token);
        HostCumulativeMetricsSnapshot GetCumulativeSnapshot(HostFailureCounts counts);
        HostWindowedMetricsSnapshot GetWindowedSnapshotAndReset(HostFailureCounts windowCounts);
    }

    public interface IHostMetricsAggregatorFactory
    {
        IHostMetricsAggregator GetOrCreate(System.Uri targetUri);
        IHostMetricsAggregator GetOrCreate(System.Uri targetUri, System.Guid requestId);
        IHostMetricsAggregator GetOrCreate(HostKey hostKey);
        IHostMetricsAggregator GetOrCreate(HostKey hostKey, System.Guid requestId);
        ValueTask<bool?> ClassifyResponseAsync(System.Guid requestId, int statusCode, CancellationToken token);
        bool TryGet(HostKey hostKey, out IHostMetricsAggregator aggregator);
        IReadOnlyList<HostCumulativeMetricsSnapshot> GetLatestCumulativeSnapshots();
        void Prefill();
    }
}