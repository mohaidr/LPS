#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Domain.Domain.Common.Interfaces;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Entity;
using LPS.Infrastructure.Monitoring.Cumulative;
using LPS.Infrastructure.Monitoring.Windowed;
using LPS.Infrastructure.Monitoring.Metrics;

namespace LPS.Infrastructure.Monitoring.Hosts
{
    public sealed class HostMetricsAggregatorFactory : IHostMetricsAggregatorFactory, IDisposable
    {
        private sealed record Entry(
            IHostMetricsAggregator Aggregator,
            HostWindowedMetricsCollector? WindowedCollector,
            HostCumulativeMetricsCollector? CumulativeCollector);

        private readonly ConcurrentDictionary<HostKey, Lazy<Entry>> _aggregators = new();
        private readonly IHostWindowedMetricsQueue? _windowedQueue;
        private readonly IWindowedMetricsCoordinator? _windowedCoordinator;
        private readonly IHostCumulativeMetricsQueue? _cumulativeQueue;
        private readonly ICumulativeMetricsCoordinator? _cumulativeCoordinator;
        private readonly IMetricAggregatorFactory? _metricAggregatorFactory;
        private readonly IRuntimeEntityRegistryService? _runtimeEntityRegistryService;
        private readonly ILiveMetricDataStore? _liveMetricDataStore;
        private readonly HostExecutionStatusTracker? _executionStatus;
        private readonly ICoolingTracker? _coolingTracker;
        private readonly IRuleService? _rulesService;
        private readonly IHistoricalHostMetricDataStore? _history;
        private bool _disposed;

        public HostMetricsAggregatorFactory()
        {
        }

        public HostMetricsAggregatorFactory(
            IHostWindowedMetricsQueue windowedQueue,
            IWindowedMetricsCoordinator windowedCoordinator,
            IHostCumulativeMetricsQueue cumulativeQueue,
            ICumulativeMetricsCoordinator cumulativeCoordinator,
            IMetricAggregatorFactory metricAggregatorFactory,
            IRuntimeEntityRegistryService runtimeEntityRegistryService,
            IIterationStatusMonitor iterationStatusMonitor,
            ILiveMetricDataStore liveMetricDataStore,
            ICoolingTracker? coolingTracker = null,
            IRuleService? rulesService = null,
            IHistoricalHostMetricDataStore? history = null)
        {
            _windowedQueue = windowedQueue;
            _windowedCoordinator = windowedCoordinator;
            _cumulativeQueue = cumulativeQueue;
            _cumulativeCoordinator = cumulativeCoordinator;
            _metricAggregatorFactory = metricAggregatorFactory;
            _runtimeEntityRegistryService = runtimeEntityRegistryService;
            _liveMetricDataStore = liveMetricDataStore;
            _coolingTracker = coolingTracker;
            _rulesService = rulesService;
            _history = history;
            _executionStatus = new HostExecutionStatusTracker(iterationStatusMonitor);
        }

        public IHostMetricsAggregator GetOrCreate(Uri targetUri) => GetOrCreate(HostKey.From(targetUri));

        public IHostMetricsAggregator GetOrCreate(HostKey hostKey)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return _aggregators.GetOrAdd(
                hostKey,
                key => new Lazy<Entry>(
                    () => CreateEntry(key),
                    isThreadSafe: true)).Value.Aggregator;
        }

        public IHostMetricsAggregator GetOrCreate(Uri targetUri, Guid requestId) =>
            GetOrCreate(HostKey.From(targetUri), requestId);

        public IHostMetricsAggregator GetOrCreate(HostKey hostKey, Guid requestId)
        {
            var aggregator = GetOrCreate(hostKey);
            var iteration = _metricAggregatorFactory?.Iterations
                .SingleOrDefault(candidate => candidate.HttpRequests.Any(request => request.Id == requestId));

            if (iteration != null)
                _executionStatus?.Track(hostKey, iteration, requestId);

            return aggregator;
        }

        public async ValueTask<bool?> ClassifyResponseAsync(Guid requestId, int statusCode, CancellationToken token)
        {
            // Standalone factories have no rule context; their callers supply snapshot counts.
            if (_metricAggregatorFactory == null) return null;
            if (requestId == Guid.Empty)
                throw new InvalidOperationException("Host response attribution requires a request ID. The master and all workers must use matching builds.");
            if (_rulesService == null)
                throw new InvalidOperationException("Host response attribution requires the rule service.");
            if (!_metricAggregatorFactory.TryGetForRequest(requestId, out var aggregators) ||
                aggregators.OfType<BaseMetricAggregator>().FirstOrDefault() is not { } aggregator ||
                await aggregator.GetSnapshotAsync(token) is not HttpMetricSnapshot snapshot)
                throw new InvalidOperationException($"No metric scope was found for request '{requestId}'.");
            return _rulesService.IsErrorStatusCode(aggregator.HttpIteration, snapshot.RoundName, statusCode);
        }

        // Pre-create aggregators and seed status for every iteration whose host is already resolved
        // (non-placeholder), so host status reflects the full iteration set from the start.
        public void Prefill()
        {
            if (_runtimeEntityRegistryService == null)
                return;

            foreach (var iteration in _runtimeEntityRegistryService.Query<HttpIteration>())
            {
                foreach (var request in iteration.HttpRequests)
                {
                    var url = request.Url;
                    if (url is null || string.IsNullOrEmpty(url.HostName) || url.HostName.IsPlaceholder())
                        continue;
                    if (!Uri.TryCreate(url.BaseUrl, UriKind.Absolute, out var uri))
                        continue;
                    var hostKey = HostKey.From(uri);
                    GetOrCreate(hostKey);
                    _executionStatus?.Track(hostKey, iteration, request.Id);
                }
            }
        }

        public bool TryGet(HostKey hostKey, out IHostMetricsAggregator aggregator)
        {
            if (_aggregators.TryGetValue(hostKey, out var lazy))
            {
                aggregator = lazy.Value.Aggregator;
                return true;
            }

            aggregator = null!;
            return false;
        }

        public IReadOnlyList<HostCumulativeMetricsSnapshot> GetLatestCumulativeSnapshots() =>
            _aggregators.Values
                .Where(entry => entry.IsValueCreated)
                .Select(entry => entry.Value.CumulativeCollector?.LatestSnapshot)
                .OfType<HostCumulativeMetricsSnapshot>()
                .ToArray();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var lazy in _aggregators.Values)
            {
                if (!lazy.IsValueCreated) continue;

                lazy.Value.WindowedCollector?.Dispose();
                lazy.Value.CumulativeCollector?.Dispose();
                if (lazy.Value.Aggregator is IDisposable disposable)
                    disposable.Dispose();
            }

            _aggregators.Clear();
        }

        private Entry CreateEntry(HostKey hostKey)
        {
            var aggregator = new HostMetricsAggregator(hostKey);
            var windowedCollector = _windowedQueue != null && _windowedCoordinator != null
                ? new HostWindowedMetricsCollector(aggregator, _windowedQueue, _windowedCoordinator, _executionStatus, _liveMetricDataStore, _coolingTracker, _history)
                : null;
            var cumulativeCollector = _cumulativeQueue != null && _cumulativeCoordinator != null
                ? new HostCumulativeMetricsCollector(aggregator, _cumulativeQueue, _cumulativeCoordinator, _executionStatus, _liveMetricDataStore, _metricAggregatorFactory, _history)
                : null;

            return new Entry(aggregator, windowedCollector, cumulativeCollector);
        }
    }
}