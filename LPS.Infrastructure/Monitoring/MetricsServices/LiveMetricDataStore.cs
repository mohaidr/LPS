using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Metrics;

namespace LPS.Infrastructure.Monitoring.MetricsServices
{
    /// <summary>
    /// Live in-memory store for metric snapshots grouped by IterationId and MetricType.
    /// Provides real-time access to the latest metrics for UI, gRPC queries, and cross-metric dependencies.
    /// Keeps limited history (reduced capacity) since cumulative metrics are pushed directly from aggregators.
    /// Thread-safe, lock-free hot path with ConcurrentDictionary + ConcurrentQueue.
    /// </summary>
    public sealed class LiveMetricDataStore : ILiveMetricDataStore
    {
        private readonly ILogger _logger;
        private readonly IRuntimeOperationIdProvider _op;

        // Reduced capacity - we only need recent history, not full test history
        private readonly int _perTypeCapacity;

        private sealed class PerType
        {
            public readonly ConcurrentQueue<HttpMetricSnapshot> Queue = new();
            private HttpMetricSnapshot? _latest; // atomic “last item”
            public HttpMetricSnapshot? Latest => Volatile.Read(ref _latest);
            public void SetLatest(HttpMetricSnapshot s) => Volatile.Write(ref _latest, s);
            public int Count; // approximate, maintained with Interlocked
        }

        private sealed class Entry
        {
            public HttpIteration Iteration { get; }
            // One record per metric type
            public ConcurrentDictionary<LPSMetricType, PerType> Types { get; } = new();
            public Entry(HttpIteration iteration) => Iteration = iteration;
        }

        // IterationId -> Entry
        private readonly ConcurrentDictionary<Guid, Entry> _store = new();

        public LiveMetricDataStore(
            ILogger logger,
            IRuntimeOperationIdProvider runtimeOperationIdProvider,
            int perTypeCapacity = 256)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _op = runtimeOperationIdProvider ?? throw new ArgumentNullException(nameof(runtimeOperationIdProvider));
            _perTypeCapacity = perTypeCapacity > 0 ? perTypeCapacity : throw new ArgumentOutOfRangeException(nameof(perTypeCapacity));
        }

        public async ValueTask PushAsync(HttpIteration iteration, HttpMetricSnapshot snapshot, CancellationToken token = default)
        {
            if (iteration is null)
            {
                await _logger.LogAsync("Iteration was not provided", LPSLoggingLevel.Error, token);
                throw new ArgumentNullException(nameof(iteration));
            }
            if (snapshot is null)
            {
                await _logger.LogAsync("snapshot was not provided", LPSLoggingLevel.Error, token);

                throw new ArgumentNullException(nameof(snapshot));
            }

            var entry = _store.GetOrAdd(snapshot.PageId ?? iteration.Id, _ => new Entry(iteration));
            var per = entry.Types.GetOrAdd(snapshot.MetricType, _ => new PerType());

            // Push to history
            per.Queue.Enqueue(snapshot);
            Interlocked.Increment(ref per.Count);

            // Publish latest (O(1), lock-free)
            per.SetLatest(snapshot);

            // Best-effort bound without O(n) q.Count
            while (Volatile.Read(ref per.Count) > _perTypeCapacity && per.Queue.TryDequeue(out _))
            {
                Interlocked.Decrement(ref per.Count);
            }
        }

        public bool TryGet(Guid iterationId, LPSMetricType metricType, out IReadOnlyList<HttpMetricSnapshot> snapshots)
        {
            snapshots = Array.Empty<HttpMetricSnapshot>();

            if (!_store.TryGetValue(iterationId, out var entry)) return false;
            if (!entry.Types.TryGetValue(metricType, out var per)) return false;

            snapshots = per.Queue.ToArray(); // snapshot the queue
            return snapshots.Count > 0;
        }

        // latest snapshot per metric type for the iteration
        public bool TryGetLatest<TSnapshot>(Guid iterationId, LPSMetricType metricType, out TSnapshot? snapshot)
            where TSnapshot : HttpMetricSnapshot
        {
            snapshot = null;

            if (!_store.TryGetValue(iterationId, out var entry)) return false;
            if (!entry.Types.TryGetValue(metricType, out var per)) return false;

            var last = per.Latest;
            if (last is TSnapshot typed)
            {
                snapshot = typed;
                return true;
            }
            return false;
        }

        // latest snapshot of all metric types for the iteration
        public bool TryGetLatest(Guid iterationId, out IReadOnlyList<HttpMetricSnapshot> snapshots)
        {
            snapshots = Array.Empty<HttpMetricSnapshot>();
            if (!_store.TryGetValue(iterationId, out var entry)) return false;

            var list = new List<HttpMetricSnapshot>(capacity: entry.Types.Count);
            foreach (var per in entry.Types.Values)
            {
                var last = per.Latest;
                if (last is not null) list.Add(last);
            }

            snapshots = list;
            return list.Count > 0;
        }


        // all snapshots across all metric types for the iteration
        public bool TryGet(Guid iterationId, out IReadOnlyList<HttpMetricSnapshot> snapshots)
        {
            snapshots = Array.Empty<HttpMetricSnapshot>();
            if (!_store.TryGetValue(iterationId, out var entry)) return false;

            var list = new List<HttpMetricSnapshot>(capacity: 256);
            foreach (var per in entry.Types.Values)
            {
                var arr = per.Queue.ToArray(); // FIFO preserved per type
                if (arr.Length > 0) list.AddRange(arr);
            }

            snapshots = list;
            return list.Count > 0;
        }


        public IEnumerable<HttpIteration> Iterations =>
            _store.Values.Select(e => e.Iteration).DistinctBy(iteration => iteration.Id);

        public bool Remove(Guid iterationId) =>
            RemoveIteration(iterationId);

        private bool RemoveIteration(Guid iterationId)
        {
            var removed = false;
            foreach (var entry in _store.Where(pair => pair.Value.Iteration.Id == iterationId))
                removed |= _store.TryRemove(entry.Key, out _);
            return removed;
        }

        public void Clear() => _store.Clear();
    }
}
