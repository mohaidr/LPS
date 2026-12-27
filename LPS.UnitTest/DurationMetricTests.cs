using System.Text.Json;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Metrics;
using Moq;

namespace LPS.UnitTest
{
    public class DurationMetricTests
    {
        [Fact]
        public void LatencyMetric_NegativeValue_IsRecordedAsZero()
        {
            var metric = new DurationMetricSnapshot.LatencyMetric();

            metric.Update(-0.5);

            Assert.Equal(0, metric.Min);
            Assert.Equal(0, metric.Average);
            Assert.Equal(0, metric.P99);
        }

        [Fact]
        public void LatencyMetric_ZeroValues_AreIncludedInPercentiles()
        {
            var metric = new DurationMetricSnapshot.LatencyMetric();

            metric.Update(0);
            metric.Update(0);
            metric.Update(100);

            Assert.Equal(0, metric.P50);
            Assert.Equal(100, metric.P90);
        }

        [Fact]
        public void LatencyMetric_ValueAboveHistogramRange_DoesNotThrow()
        {
            var metric = new DurationMetricSnapshot.LatencyMetric();

            metric.Update(1000001);

            Assert.Equal(1000001, metric.Max);
            Assert.InRange(metric.P99, 1000000, 1001000);
        }

        [Fact]
        public void LatencyMetric_NonFiniteValue_IsIgnored()
        {
            var metric = new DurationMetricSnapshot.LatencyMetric();

            metric.Update(double.NaN);
            metric.Update(double.PositiveInfinity);

            Assert.Equal(0, metric.Sum);
            Assert.Equal(0, metric.Average);
        }

        [Fact]
        public async Task SnapshotCopy_PreservesAllStatisticsWhenMoreSamplesAreRecorded()
        {
            var snapshot = CreateSnapshot();
            foreach (var metric in Enum.GetValues<DurationMetricType>())
            {
                await snapshot.UpdateAsync(metric, 10 + (int)metric, CancellationToken.None);
                await snapshot.UpdateAsync(metric, 20 + (int)metric, CancellationToken.None);
            }

            var summary = snapshot.CreateCopy();
            var published = JsonSerializer.Serialize(summary);
            Assert.Equal(JsonSerializer.Serialize(snapshot), published);
            Assert.Equal(2, summary.ServerAppTime.SampleCount);
            Assert.Equal(snapshot.TimeStamp, summary.TimeStamp);

            await snapshot.UpdateAsync(DurationMetricType.ServerTimeApp, 100, CancellationToken.None);

            Assert.Equal(100, snapshot.ServerAppTime.P95);
            Assert.Equal(published, JsonSerializer.Serialize(summary));
        }

        [Fact]
        public void SnapshotCopies_StayWithinScalarAllocationBudget()
        {
            var snapshot = CreateSnapshot();
            snapshot.TotalTime.Update(25);
            snapshot.ServerAppTime.Update(10);
            _ = snapshot.CreateCopy();

            const int copies = 32;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < copies; i++)
                _ = snapshot.CreateCopy();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(allocated <= copies * 2048L,
                $"{copies} duration snapshots allocated {allocated:N0} bytes, exceeding 2 KiB per copy.");
        }

        private static DurationMetricSnapshot CreateSnapshot() =>
            new("Main", Guid.NewGuid(), "Journey", "GET", "https://example.test/", "2.0", Mock.Of<ILogger>());
    }
}