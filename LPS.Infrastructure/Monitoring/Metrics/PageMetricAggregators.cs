#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Cumulative;
using LPS.Infrastructure.Monitoring.Windowed;

namespace LPS.Infrastructure.Monitoring.Metrics;

public sealed class PageMetricAggregators
{
    public HttpRequest Request { get; }
    public int Index { get; }
    public string Name => string.IsNullOrWhiteSpace(Request.Name) ? $"Page {Index + 1}" : Request.Name;
    public IReadOnlyList<IMetricAggregator> Aggregators { get; }

    public PageMetricAggregators(HttpRequest request, int index, IReadOnlyList<IMetricAggregator> aggregators)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        Index = index;
        Aggregators = aggregators ?? throw new ArgumentNullException(nameof(aggregators));
    }

    public async Task ReconcileAsync(CancellationToken token)
    {
        await Aggregators.OfType<ResponseCodeMetricAggregator>().Single().FlushAsync(token);
        await Aggregators.OfType<ThroughputMetricAggregator>().Single().ReconcileAsync(token);
    }

    public CumulativePageSnapshot GetCumulativeSnapshot() => new()
    {
        PageId = Request.Id,
        PageIndex = Index,
        PageName = Name,
        TargetUrl = Request.Url.Url,
        HttpMethod = Request.HttpMethod,
        HttpVersion = Request.HttpVersion,
        Throughput = Aggregators.OfType<ThroughputMetricAggregator>().Single().GetCumulativeData(out _),
        Duration = Aggregators.OfType<DurationMetricAggregator>().Single().GetCumulativeData(),
        ResponseCodes = Aggregators.OfType<ResponseCodeMetricAggregator>().Single().GetCumulativeData(),
        DataTransmission = Aggregators.OfType<DataTransmissionMetricAggregator>().Single().GetCumulativeData()
    };

    public WindowedPageSnapshot GetWindowSnapshot(bool isFinal)
    {
        var duration = Aggregators.OfType<WindowedDurationAggregator>().Single();
        var throughput = Aggregators.OfType<WindowedThroughputAggregator>().Single();
        var responses = Aggregators.OfType<WindowedResponseCodeAggregator>().Single();
        var transmission = Aggregators.OfType<WindowedDataTransmissionAggregator>().Single();
        return new()
        {
            PageId = Request.Id,
            PageIndex = Index,
            PageName = Name,
            TargetUrl = Request.Url.Url,
            HttpMethod = Request.HttpMethod,
            HttpVersion = Request.HttpVersion,
            Duration = isFinal ? duration.GetCurrentWindowData() : duration.GetWindowDataAndReset(),
            Throughput = isFinal ? throughput.GetCurrentWindowData() : throughput.GetWindowDataAndReset(),
            ResponseCodes = isFinal ? responses.GetCurrentWindowData() : responses.GetWindowDataAndReset(),
            DataTransmission = isFinal ? transmission.GetCurrentWindowData() : transmission.GetWindowDataAndReset()
        };
    }
}
