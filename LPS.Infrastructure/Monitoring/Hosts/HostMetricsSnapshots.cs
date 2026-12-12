#nullable enable
using System;
using System.Collections.Generic;
using LPS.Domain;
using LPS.Infrastructure.Monitoring.Cumulative;
using LPS.Infrastructure.Monitoring.Windowed;

namespace LPS.Infrastructure.Monitoring.Hosts
{
    /// <summary>Rule-based success/failure totals folded from a host's iterations.</summary>
    public readonly record struct HostFailureCounts(long Successful, long Failed);

    public sealed class HostCumulativeMetricsSnapshot
    {
        public long SnapshotSequence { get; internal set; }
        public HostKey HostKey { get; init; }
        public DateTime Timestamp { get; init; } = DateTime.UtcNow;
        public string ExecutionStatus { get; set; } = "Ongoing";
        public bool IsFinal { get; set; }
        public CumulativeThroughputData Throughput { get; init; } = new();
        public CumulativeDurationData Duration { get; init; } = new();
        public CumulativeDataTransmissionData DataTransmission { get; init; } = new();
        public CumulativeResponseCodeData ResponseCodes { get; init; } = new();
    }

    public sealed class HostWindowedMetricsSnapshot
    {
        public long SnapshotSequence { get; internal set; }
        public HostKey HostKey { get; init; }
        public DateTime WindowStart { get; init; }
        public DateTime WindowEnd { get; init; }
        public string ExecutionStatus { get; set; } = "Ongoing";
        public bool IsFinal { get; set; }
        public IReadOnlyList<CoolingPeriod> CoolingPeriods { get; set; } = Array.Empty<CoolingPeriod>();
        public WindowedThroughputData Throughput { get; init; } = new();
        public WindowedDurationData Duration { get; init; } = new();
        public WindowedDataTransmissionData DataTransmission { get; init; } = new();
        public WindowedResponseCodeData ResponseCodes { get; init; } = new();
    }
}