#nullable enable
using System;
using LPS.Infrastructure.Monitoring.Windowed;

namespace LPS.Infrastructure.Monitoring.Metrics;

public sealed class SequenceMetricData
{
    public long StartedCount { get; init; }
    public long CompletedCount { get; init; }
    public long InterruptedCount { get; init; }
    public WindowedTimingMetric Duration { get; init; } = new();
}

public sealed class SequenceMetrics
{
    private readonly object _gate = new();
    private long _started, _completed, _interrupted;
    private long _windowStarted, _windowCompleted, _windowInterrupted;
    private WindowedTimingAccumulator _duration = new();
    private WindowedTimingAccumulator _windowDuration = new();

    public void RecordStarted()
    {
        lock (_gate)
        {
            _started++;
            _windowStarted++;
        }
    }

    public void RecordFinished(double elapsedMs, bool completed)
    {
        if (!double.IsFinite(elapsedMs) || elapsedMs < 0)
            throw new ArgumentOutOfRangeException(nameof(elapsedMs));
        lock (_gate)
        {
            if (completed) { _completed++; _windowCompleted++; }
            else { _interrupted++; _windowInterrupted++; }
            _duration.Record(elapsedMs);
            _windowDuration.Record(elapsedMs);
        }
    }

    public SequenceMetricData GetCumulativeData()
    {
        lock (_gate)
            return new() { StartedCount = _started, CompletedCount = _completed, InterruptedCount = _interrupted, Duration = _duration.ToMetric() };
    }

    public SequenceMetricData GetWindowData(bool isFinal)
    {
        lock (_gate)
        {
            var data = new SequenceMetricData
            {
                StartedCount = _windowStarted, CompletedCount = _windowCompleted,
                InterruptedCount = _windowInterrupted, Duration = _windowDuration.ToMetric()
            };
            if (!isFinal)
            {
                _windowStarted = _windowCompleted = _windowInterrupted = 0;
                _windowDuration = new();
            }
            return data;
        }
    }
}
