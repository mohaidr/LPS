#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Infrastructure.Monitoring.Metrics;

namespace LPS.Infrastructure.Monitoring.Hosts
{
    internal sealed class HostMetricsAggregator : IHostMetricsAggregator, IDisposable
    {
        private readonly SemaphoreSlim _windowSnapshotSemaphore = new(1, 1);

        private readonly HostCumulativeThroughputAggregator _cumulativeThroughput = new();
        private readonly HostCumulativeDurationAggregator _cumulativeDuration = new();
        private readonly HostCumulativeResponseCodeAggregator _cumulativeResponseCodes = new();
        private readonly HostCumulativeDataTransmissionAggregator _cumulativeDataTransmission = new();

        private readonly HostWindowedThroughputAggregator _windowedThroughput = new();
        private readonly HostWindowedDurationAggregator _windowedDuration = new();
        private readonly HostWindowedResponseCodeAggregator _windowedResponseCodes = new();
        private readonly HostWindowedDataTransmissionAggregator _windowedDataTransmission = new();

        private readonly DateTime _startedAt = DateTime.UtcNow;
        private DateTime _windowStartedAt = DateTime.UtcNow;
        private bool _disposed;
        private long _successful;
        private long _failed;
        private long _lastWindowSuccessful;
        private long _lastWindowFailed;
        private bool _hasRuleResults;

        public HostMetricsAggregator(HostKey hostKey)
        {
            HostKey = hostKey;
        }

        public HostKey HostKey { get; }

        public async ValueTask IncreaseConnectionsCountAsync(CancellationToken token)
        {
            ThrowIfDisposed();
            await _cumulativeThroughput.IncreaseConnectionsCountAsync(token).ConfigureAwait(false);
            await _windowedThroughput.IncreaseConnectionsCountAsync(token).ConfigureAwait(false);
        }

        public async ValueTask DecreaseConnectionsCountAsync(CancellationToken token)
        {
            ThrowIfDisposed();
            await _cumulativeThroughput.DecreaseConnectionsCountAsync(token).ConfigureAwait(false);
            await _windowedThroughput.DecreaseConnectionsCountAsync(token).ConfigureAwait(false);
        }

        public async ValueTask IncreaseSkippedRequestsCountAsync(CancellationToken token)
        {
            ThrowIfDisposed();
            await _cumulativeThroughput.IncreaseSkippedRequestsCountAsync(token).ConfigureAwait(false);
            await _windowedThroughput.IncreaseSkippedRequestsCountAsync(token).ConfigureAwait(false);
        }

        public async ValueTask UpdateResponseAsync(HttpResponse.SetupCommand response, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(response);
            ThrowIfDisposed();

            await _cumulativeResponseCodes.UpdateAsync(response, token).ConfigureAwait(false);
            await _windowedResponseCodes.UpdateAsync(response, token).ConfigureAwait(false);
        }

        public async ValueTask UpdateDurationAsync(DurationMetricType metricType, double valueMs, CancellationToken token)
        {
            ThrowIfDisposed();
            await _cumulativeDuration.UpdateAsync(metricType, valueMs, token).ConfigureAwait(false);
            await _windowedDuration.UpdateAsync(metricType, valueMs, token).ConfigureAwait(false);
        }

        public void RecordRuleResult(bool failed)
        {
            ThrowIfDisposed();
            if (failed) Interlocked.Increment(ref _failed);
            else Interlocked.Increment(ref _successful);
            Volatile.Write(ref _hasRuleResults, true);
        }

        private HostFailureCounts? RuleCounts => Volatile.Read(ref _hasRuleResults)
            ? new HostFailureCounts(Interlocked.Read(ref _successful), Interlocked.Read(ref _failed))
            : null;

        public async ValueTask UpdateDataSentAsync(double totalBytes, CancellationToken token)
        {
            ThrowIfDisposed();
            await _cumulativeDataTransmission.UpdateDataSentAsync(totalBytes, token).ConfigureAwait(false);
            await _windowedDataTransmission.UpdateDataSentAsync(totalBytes, token).ConfigureAwait(false);
        }

        public async ValueTask UpdateDataReceivedAsync(double totalBytes, CancellationToken token)
        {
            ThrowIfDisposed();
            await _cumulativeDataTransmission.UpdateDataReceivedAsync(totalBytes, token).ConfigureAwait(false);
            await _windowedDataTransmission.UpdateDataReceivedAsync(totalBytes, token).ConfigureAwait(false);
        }

        public HostCumulativeMetricsSnapshot GetCumulativeSnapshot(HostFailureCounts counts)
        {
            ThrowIfDisposed();
            var timestamp = DateTime.UtcNow;
            var elapsedSeconds = Math.Max((timestamp - _startedAt).TotalSeconds, 0.001);
            counts = RuleCounts ?? counts;
            var throughput = _cumulativeThroughput.GetCumulativeData(elapsedSeconds, counts.Successful, counts.Failed);

            return new HostCumulativeMetricsSnapshot
            {
                HostKey = HostKey,
                Timestamp = timestamp,
                Throughput = throughput,
                Duration = _cumulativeDuration.GetCumulativeData(),
                DataTransmission = _cumulativeDataTransmission.GetCumulativeData(elapsedSeconds, throughput.RequestsCount),
                ResponseCodes = _cumulativeResponseCodes.GetCumulativeData()
            };
        }

        public HostWindowedMetricsSnapshot GetWindowedSnapshotAndReset(HostFailureCounts windowCounts)
        {
            _windowSnapshotSemaphore.Wait();
            try
            {
                ThrowIfDisposed();
                var windowEnd = DateTime.UtcNow;
                var elapsedSeconds = Math.Max((windowEnd - _windowStartedAt).TotalSeconds, 0.001);
                if (RuleCounts is { } total)
                {
                    windowCounts = new HostFailureCounts(
                        Math.Max(0, total.Successful - _lastWindowSuccessful),
                        Math.Max(0, total.Failed - _lastWindowFailed));
                    _lastWindowSuccessful = total.Successful;
                    _lastWindowFailed = total.Failed;
                }
                var snapshot = new HostWindowedMetricsSnapshot
                {
                    HostKey = HostKey,
                    WindowStart = _windowStartedAt,
                    WindowEnd = windowEnd,
                    Throughput = _windowedThroughput.GetWindowDataAndReset(elapsedSeconds, windowCounts.Successful, windowCounts.Failed),
                    Duration = _windowedDuration.GetWindowDataAndReset(),
                    DataTransmission = _windowedDataTransmission.GetWindowDataAndReset(elapsedSeconds),
                    ResponseCodes = _windowedResponseCodes.GetWindowDataAndReset()
                };

                _windowStartedAt = windowEnd;
                return snapshot;
            }
            finally
            {
                _windowSnapshotSemaphore.Release();
            }
        }

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cumulativeThroughput.Dispose();
            _cumulativeDuration.Dispose();
            _cumulativeResponseCodes.Dispose();
            _cumulativeDataTransmission.Dispose();
            _windowedThroughput.Dispose();
            _windowedDuration.Dispose();
            _windowedResponseCodes.Dispose();
            _windowedDataTransmission.Dispose();
            _windowSnapshotSemaphore.Dispose();
        }
    }
}