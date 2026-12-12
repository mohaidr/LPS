#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace LPS.Infrastructure.Monitoring.Hosts
{
    public interface IHistoricalHostMetricDataStore
    {
        void Push(HostCumulativeMetricsSnapshot snapshot);
        void Push(HostWindowedMetricsSnapshot snapshot);
        IReadOnlyList<HostCumulativeMetricsSnapshot> GetCumulative(HostKey host);
        IReadOnlyList<HostWindowedMetricsSnapshot> GetWindowed(HostKey host);
    }

    public sealed class HistoricalHostMetricDataStore : IHistoricalHostMetricDataStore
    {
        private sealed class History<T>(int capacity)
        {
            private readonly Queue<T> _snapshots = new();
            private readonly object _gate = new();

            public void Push(T snapshot)
            {
                lock (_gate)
                {
                    _snapshots.Enqueue(snapshot);
                    while (_snapshots.Count > capacity) _snapshots.Dequeue();
                }
            }

            public T[] Read()
            {
                lock (_gate) return _snapshots.ToArray();
            }
        }

        private readonly ConcurrentDictionary<HostKey, History<HostCumulativeMetricsSnapshot>> _cumulative = new();
        private readonly ConcurrentDictionary<HostKey, History<HostWindowedMetricsSnapshot>> _windowed = new();
        private readonly int _capacity;

        public HistoricalHostMetricDataStore(int capacity = 2048)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            _capacity = capacity;
        }

        public void Push(HostCumulativeMetricsSnapshot snapshot) =>
            _cumulative.GetOrAdd(snapshot.HostKey, _ => new(_capacity)).Push(snapshot);

        public void Push(HostWindowedMetricsSnapshot snapshot) =>
            _windowed.GetOrAdd(snapshot.HostKey, _ => new(_capacity)).Push(snapshot);

        public IReadOnlyList<HostCumulativeMetricsSnapshot> GetCumulative(HostKey host) =>
            _cumulative.TryGetValue(host, out var history) ? history.Read() : Array.Empty<HostCumulativeMetricsSnapshot>();

        public IReadOnlyList<HostWindowedMetricsSnapshot> GetWindowed(HostKey host) =>
            _windowed.TryGetValue(host, out var history) ? history.Read() : Array.Empty<HostWindowedMetricsSnapshot>();
    }
}
