using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ServerTiming;
using LPS.Infrastructure.Monitoring.Hosts;
using LPS.Infrastructure.Monitoring.Metrics;

namespace LPS.Infrastructure.LPSClients;

internal readonly record struct HttpRequestTiming(
    TimeSpan Headers, TimeSpan Receiving, double Dns, double Tcp, double Tls, double Sending, double Waiting);

internal sealed class HttpRequestMetrics(
    IMetricsService metrics, IHostMetricsService hosts, string? serverTimeHeader, ServerTimeFormat serverTimeFormat)
{
    public HttpContent TrackUpload(HttpRequest request, HttpRequestMessage message, HostKey host, CancellationToken token)
    {
        var progress = new Progress<long>(async bytes =>
        {
            await metrics.TryUpdateDataSentAsync(request.Id, bytes, token);
            await hosts.UpdateDataSentAsync(host, bytes, token);
        });
        return new ProgressContent(message.Content!, progress, message, token);
    }

    public async Task StartingAsync(Guid requestId, HostKey host, CancellationToken token)
    {
        await metrics.TryIncreaseConnectionsCountAsync(requestId, token);
        await hosts.IncreaseConnectionsCountAsync(host, requestId, token);
    }

    public async Task CompletedAsync(HttpRequest request, HostKey host, HttpResponse.SetupCommand response,
        HttpResponseMessage message, HttpRequestTiming timing, CancellationToken token)
    {
        await PublishAsync(request.Id, host, response, timing, token);
        await UpdateDurationAsync(request.Id, host, DurationMetricType.TimeToFirstByte,
            timing.Headers.TotalMilliseconds + timing.Dns + timing.Tcp + timing.Tls, token);
        if (ServerTimingParser.TryParse(message.Headers, serverTimeHeader, serverTimeFormat, out var server))
        {
            if (server.Total > 0)
                await UpdateDurationAsync(request.Id, host, DurationMetricType.ServerTime, server.Total, token);
            if (server.DB > 0)
                await UpdateDurationAsync(request.Id, host, DurationMetricType.ServerTimeDB, server.DB, token);
            if (server.Cache > 0)
                await UpdateDurationAsync(request.Id, host, DurationMetricType.ServerTimeCache, server.Cache, token);
            if (server.App > 0)
                await UpdateDurationAsync(request.Id, host, DurationMetricType.ServerTimeApp, server.App, token);
        }
        await metrics.TryDecreaseConnectionsCountAsync(request.Id, token);
        await hosts.DecreaseConnectionsCountAsync(host, token);
    }

    public async Task FailedAsync(Guid requestId, HostKey? host, HttpResponse.SetupCommand response,
        HttpRequestTiming timing, CancellationToken token)
    {
        await metrics.TryDecreaseConnectionsCountAsync(requestId, token);
        if (host != null)
            await hosts.DecreaseConnectionsCountAsync(host.Value, token);
        await PublishAsync(requestId, host, response, timing, token);
    }

    private async Task PublishAsync(Guid requestId, HostKey? host, HttpResponse.SetupCommand response,
        HttpRequestTiming timing, CancellationToken token)
    {
        await metrics.TryUpdateResponseMetricsAsync(requestId, response, token);
        if (host != null)
            await hosts.UpdateResponseAsync(host.Value, requestId, response, token);
        await UpdateDurationAsync(requestId, host, DurationMetricType.ReceivingTime, timing.Receiving.TotalMilliseconds, token);
        await UpdateDurationAsync(requestId, host, DurationMetricType.TotalTime, response.TotalTime.TotalMilliseconds, token);
        await UpdateDurationAsync(requestId, host, DurationMetricType.TCPHandshakeTime, timing.Tcp, token);
        await UpdateDurationAsync(requestId, host, DurationMetricType.TLSHandshakeTime, timing.Tls, token);
        await UpdateDurationAsync(requestId, host, DurationMetricType.SendingTime, timing.Sending, token);
        await UpdateDurationAsync(requestId, host, DurationMetricType.WaitingTime, timing.Waiting, token);
    }

    private async Task UpdateDurationAsync(Guid requestId, HostKey? host, DurationMetricType type,
        double value, CancellationToken token)
    {
        await metrics.TryUpdateDurationMetricAsync(requestId, type, value, token);
        if (host != null)
            await hosts.UpdateDurationAsync(host.Value, type, value, token);
    }
}
