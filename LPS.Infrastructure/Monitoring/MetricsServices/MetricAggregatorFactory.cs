using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Metrics;
using LPS.Infrastructure.Monitoring.Windowed;

namespace LPS.Infrastructure.Monitoring.MetricsServices
{
    /// <summary>
    /// Thread-safe factory+cache for metric aggregators per iteration.
    /// Uses iteration.Id (Guid) as stable key.
    /// Creates both cumulative and windowed aggregators.
    /// Collectors are created separately by MetricsDataMonitor.
    /// </summary>
    public sealed class MetricAggregatorFactory : IMetricAggregatorFactory, IDisposable
    {
        private readonly ILogger _logger;
        private readonly IRuntimeOperationIdProvider _op;
        private readonly IMetricsVariableService _metricsVarSvc;
        private readonly ILiveMetricDataStore _metricDataStore;
        private readonly IRuleService _rulesService;
        private readonly LiveMetricsPublishingOptions _publishingOptions;

        private sealed record Entry(HttpIteration Iteration, IReadOnlyList<IMetricAggregator> Aggregators,
            IReadOnlyList<PageMetricAggregators> Pages, SequenceMetrics Sequence, SemaphoreSlim AttributionGate);

        private readonly ConcurrentDictionary<Guid, Lazy<Entry>> _cache =
            new(Environment.ProcessorCount, 31);

        public MetricAggregatorFactory(
            ILogger logger,
            IRuntimeOperationIdProvider runtimeOperationIdProvider,
            IMetricsVariableService metricsVariableService,
            ILiveMetricDataStore metricDataStore,
            IRuleService rulesService,
            LiveMetricsPublishingOptions publishingOptions)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _op = runtimeOperationIdProvider ?? throw new ArgumentNullException(nameof(runtimeOperationIdProvider));
            _metricsVarSvc = metricsVariableService ?? throw new ArgumentNullException(nameof(metricsVariableService));
            _metricDataStore = metricDataStore ?? throw new ArgumentNullException(nameof(metricDataStore));
            _rulesService = rulesService ?? throw new ArgumentNullException(nameof(rulesService));
            _publishingOptions = publishingOptions ?? throw new ArgumentNullException(nameof(publishingOptions));
            if (_publishingOptions.PublishIntervalMs <= 0)
                throw new ArgumentOutOfRangeException(nameof(publishingOptions), "PublishIntervalMs must be greater than zero.");
        }

        public IReadOnlyList<IMetricAggregator> GetOrCreate(HttpIteration iteration, string roundName)
        {
            if (iteration is null) throw new ArgumentNullException(nameof(iteration));
            if (string.IsNullOrWhiteSpace(roundName)) throw new ArgumentException("Required", nameof(roundName));

            var lazy = _cache.GetOrAdd(iteration.Id, _ =>
                new Lazy<Entry>(() => new Entry(
                    iteration,
                    CreateAggregators(roundName, iteration),
                    iteration.IsRequestSequence
                        ? iteration.HttpRequests.Select((request, index) => new PageMetricAggregators(request, index,
                            CreateAggregators(roundName, iteration, request))).ToArray()
                        : Array.Empty<PageMetricAggregators>(),
                    iteration.IsRequestSequence ? new SequenceMetrics() : null, new SemaphoreSlim(1, 1)),
                    isThreadSafe: true));

            return lazy.Value.Aggregators;
        }

        public bool TryGet(Guid iterationId, out IReadOnlyList<IMetricAggregator> aggregators)
        {
            aggregators = null!;
            if (_cache.TryGetValue(iterationId, out var lazy))
            {
                var v = lazy.Value;
                aggregators = v.Aggregators;
                return true;
            }
            return false;
        }

        public IEnumerable<HttpIteration> Iterations =>
            _cache.Values.Where(l => l.IsValueCreated).Select(l => l.Value.Iteration);

        public IReadOnlyList<PageMetricAggregators> GetPages(Guid iterationId) => _cache[iterationId].Value.Pages;
        public SequenceMetrics GetSequence(Guid iterationId) => _cache[iterationId].Value.Sequence
            ?? throw new InvalidOperationException("Sequence telemetry requires an ordered request sequence.");
        public SemaphoreSlim GetAttributionGate(Guid iterationId) => _cache[iterationId].Value.AttributionGate;

        public bool TryGetForRequest(Guid requestId, out IReadOnlyList<IMetricAggregator> aggregators)
        {
            foreach (var lazy in _cache.Values.Where(entry => entry.IsValueCreated))
            {
                var entry = lazy.Value;
                if (!entry.Iteration.HttpRequests.Any(request => request.Id == requestId)) continue;
                var page = entry.Pages.SingleOrDefault(value => value.Request.Id == requestId);
                aggregators = page == null ? entry.Aggregators : entry.Aggregators.Concat(page.Aggregators).ToArray();
                return true;
            }
            aggregators = Array.Empty<IMetricAggregator>();
            return false;
        }

        // Do not use the remove before we separate the metrics data from the aggregator
        // Because of a bad design, currently removing the aggregators means we have no reach to the metrics data snapshots
        public bool Remove(Guid iterationId, bool dispose = true)
        {
            if (_cache.TryRemove(iterationId, out var lazy))
            {
                if (dispose && lazy.IsValueCreated)
                    DisposeEntry(lazy.Value);
                return true;
            }
            return false;
        }

        public void Clear(bool dispose = true)
        {
            var entries = _cache.Values.Where(v => v.IsValueCreated).Select(v => v.Value).ToList();
            _cache.Clear();

            if (dispose)
            {
                foreach (var e in entries) DisposeEntry(e);
            }
        }

        private IReadOnlyList<IMetricAggregator> CreateAggregators(string roundName, HttpIteration httpIteration, HttpRequest pageRequest = null)
        {
            // Cumulative aggregators (these write to the metric data store)
            // Note: Stopwatches in ThroughputMetricAggregator and DataTransmissionMetricAggregator
            // are started lazily on first data record, not at creation time.
            var cumulative = new List<IMetricAggregator>
            {
                new ResponseCodeMetricAggregator(httpIteration, roundName, _logger, _op, _metricsVarSvc, _metricDataStore, _publishingOptions, pageRequest),
                new DurationMetricAggregator(httpIteration, roundName, _logger, _op, _metricsVarSvc, _metricDataStore, _publishingOptions, pageRequest),
                new ThroughputMetricAggregator(httpIteration, roundName , _logger, _op, _metricsVarSvc, _rulesService, _metricDataStore, _publishingOptions, pageRequest),
                new DataTransmissionMetricAggregator(httpIteration, roundName, _logger, _op, _metricsVarSvc, _metricDataStore, _publishingOptions, pageRequest)
            };

            // Windowed aggregators (lightweight - no queue/coordinator dependency)
            var windowedThroughput = new WindowedThroughputAggregator(httpIteration, roundName);
            var windowedResponseCode = new WindowedResponseCodeAggregator(httpIteration, roundName, _rulesService);
            
            // Wire up response code -> throughput for success/failure tracking based on failure rules
            windowedResponseCode.SetThroughputAggregator(windowedThroughput);
            
            var windowed = new List<IMetricAggregator>
            {
                new WindowedDurationAggregator(httpIteration, roundName),
                windowedThroughput,
                windowedResponseCode,
                new WindowedDataTransmissionAggregator(httpIteration, roundName)
            };

            // Return all aggregators
            var all = new List<IMetricAggregator>(cumulative.Count + windowed.Count);
            all.AddRange(cumulative);
            all.AddRange(windowed);
            return all;
        }

        private static void DisposeAggregators(IReadOnlyList<IMetricAggregator> aggregators)
        {
            foreach (var a in aggregators)
                if (a is IDisposable d) d.Dispose();
        }

        private static void DisposeEntry(Entry entry)
        {
            DisposeAggregators(entry.Aggregators);
            foreach (var page in entry.Pages) DisposeAggregators(page.Aggregators);
        }

        public void Dispose() => Clear(dispose: true);
    }
}
