#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json.Serialization;
using LPS.Domain;
using LPS.Infrastructure.Monitoring.Metrics;

namespace LPS.Infrastructure.Monitoring.Windowed
{
    /// <summary>
    /// Immutable snapshot containing windowed metrics for a single iteration.
    /// Windowed = current window period (for charts showing trends over time).
    /// </summary>
    public class WindowedIterationSnapshot
    {
        public long SnapshotSequence { get; internal set; }
        public Guid IterationId { get; init; }
        public string PlanName { get; init; } = string.Empty;
        public DateTime TestStartTime { get; init; }
        public string RoundName { get; init; } = string.Empty;
        public string IterationName { get; init; } = string.Empty;
        public string TargetUrl { get; init; } = string.Empty;
        public int WindowSequence { get; init; }
        public DateTime WindowStart { get; init; }
        public DateTime WindowEnd { get; init; }
        
        /// <summary>
        /// Execution status of the iteration (e.g., "Ongoing", "Success", "Failed").
        /// </summary>
        public string ExecutionStatus { get; init; } = "Ongoing";
        
        /// <summary>
        /// Indicates if this is the final snapshot for this iteration.
        /// Frontend should update status display when this is true.
        /// </summary>
        public bool IsFinal { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<WindowedPageSnapshot>? Pages { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SequenceMetricData? Sequence { get; init; }
        public IReadOnlyList<CoolingPeriod> CoolingPeriods { get; init; } = Array.Empty<CoolingPeriod>();

        // Windowed data (for charts - trends over time)
        public WindowedDurationData? Duration { get; init; }
        public WindowedThroughputData? Throughput { get; init; }
        public WindowedResponseCodeData? ResponseCodes { get; init; }
        public WindowedDataTransmissionData? DataTransmission { get; init; }

        public bool IsIdle => Throughput is
            { RequestsCount: 0, MaxConcurrentRequests: 0, SkippedRequestsCount: 0, SuccessfulRequestCount: 0, FailedRequestsCount: 0 }
            && (Duration?.TotalTime.Count ?? 0) == 0
            && (DataTransmission?.DataSent ?? 0) == 0
            && (DataTransmission?.DataReceived ?? 0) == 0
            && ResponseCodes?.ResponseSummaries.Exists(summary => summary.Count > 0) != true;

        public bool HasData => Duration != null || Throughput != null || 
                               ResponseCodes != null || DataTransmission != null;
    }

    public sealed class WindowedPageSnapshot
    {
        public Guid PageId { get; init; }
        public int PageIndex { get; init; }
        public string PageName { get; init; } = string.Empty;
        public string TargetUrl { get; init; } = string.Empty;
        public string HttpMethod { get; init; } = string.Empty;
        public string HttpVersion { get; init; } = string.Empty;
        public WindowedThroughputData? Throughput { get; init; }
        public WindowedDurationData? Duration { get; init; }
        public WindowedResponseCodeData? ResponseCodes { get; init; }
        public WindowedDataTransmissionData? DataTransmission { get; init; }
    }

    #region Windowed Data Types (for charts)

    /// <summary>
    /// Windowed duration/timing metrics.
    /// </summary>
    public class WindowedDurationData
    {
        public WindowedTimingMetric TotalTime { get; init; } = new();
        public WindowedTimingMetric TCPHandshakeTime { get; init; } = new();
        public WindowedTimingMetric SSLHandshakeTime { get; init; } = new();
        public WindowedTimingMetric TimeToFirstByte { get; init; } = new();
        public WindowedTimingMetric WaitingTime { get; init; } = new();
        public WindowedTimingMetric ReceivingTime { get; init; } = new();
        public WindowedTimingMetric SendingTime { get; init; } = new();
        public WindowedTimingMetric ServerTime { get; init; } = new();
        public WindowedTimingMetric ServerTimeDB { get; init; } = new();
        public WindowedTimingMetric ServerTimeCache { get; init; } = new();
        public WindowedTimingMetric ServerTimeApp { get; init; } = new();
    }

    /// <summary>
    /// Single timing metric with percentiles.
    /// </summary>
    public class WindowedTimingMetric
    {
        public int Count { get; init; }
        public double Sum { get; init; }
        public double Average { get; init; }
        public double Min { get; init; }
        public double Max { get; init; }
        public double P50 { get; init; }
        public double P90 { get; init; }
        public double P95 { get; init; }
        public double P99 { get; init; }
    }

    /// <summary>
    /// Windowed throughput metrics.
    /// </summary>
    public class WindowedThroughputData
    {
        public int RequestsCount { get; init; }
        public int SkippedRequestsCount { get; init; }
        public int SuccessfulRequestCount { get; init; }
        public int FailedRequestsCount { get; init; }
        public int MaxConcurrentRequests { get; init; }
        public double RequestsPerSecond { get; init; }
        public double ErrorRate { get; init; }

    }

    /// <summary>
    /// Windowed response code metrics.
    /// </summary>
    public class WindowedResponseCodeData
    {
        public List<WindowedResponseSummary> ResponseSummaries { get; init; } = new();

    }

    /// <summary>
    /// Single response code count.
    /// </summary>
    public class WindowedResponseSummary
    {
        public HttpStatusCode HttpStatusCode { get; init; }
        public string HttpStatusReason { get; init; } = string.Empty;
        public int Count { get; init; }
    }

    /// <summary>
    /// Windowed data transmission metrics.
    /// </summary>
    public class WindowedDataTransmissionData
    {
        public double DataSent { get; init; }
        public double DataReceived { get; init; }
        public double UpstreamThroughputBps { get; init; }
        public double DownstreamThroughputBps { get; init; }
        public double ThroughputBps { get; init; }

    }

    #endregion
}
