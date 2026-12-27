using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Threading;

namespace LPS.Infrastructure.LPSClients;

internal readonly record struct ConnectionTiming(double Dns, double Tcp, double Tls);

internal sealed class HttpConnectionTiming : IDisposable
{
    private const string HttpSource = "System.Net.Http";
    private const string ConnectionsSource = "Experimental.System.Net.Http.Connections";
    private const string DnsSource = "Experimental.System.Net.NameResolution";
    private const string SocketSource = "Experimental.System.Net.Sockets";
    private const string Request = HttpSource + ".HttpRequestOut";
    private const string Setup = ConnectionsSource + ".ConnectionSetup";
    private const string DnsLookup = DnsSource + ".DnsLookup";
    private const string SocketConnect = SocketSource + ".Connect";
    private const string PhasesKey = "LPS.ConnectionPhases";

    private static readonly AsyncLocal<HttpConnectionTiming?> Current = new();
    private static readonly TlsHandshakeListener TlsEvents = new();
    private readonly HttpConnectionTiming? _previous = Current.Value;
    private Dictionary<ActivityContext, ConnectionPhases>? _connections;
    private bool _disposed;

    static HttpConnectionTiming() => ActivitySource.AddActivityListener(new ActivityListener
    {
        ShouldListenTo = source => source.Name is HttpSource or ConnectionsSource or DnsSource or SocketSource,
        Sample = (ref ActivityCreationOptions<ActivityContext> options) => Sample(options.Name),
        SampleUsingParentId = (ref ActivityCreationOptions<string> options) => Sample(options.Name),
        ActivityStarted = activity =>
        {
            if (activity.OperationName == Setup && Current.Value != null)
                activity.SetCustomProperty(PhasesKey, new ConnectionPhases());
        },
        ActivityStopped = OnActivityStopped
    });

    public HttpConnectionTiming() => Current.Value = this;

    public ConnectionTiming Durations { get; private set; }

    private static ActivitySamplingResult Sample(string operation) =>
        Current.Value != null && operation is Request or Setup or DnsLookup or SocketConnect
            ? ActivitySamplingResult.AllData : ActivitySamplingResult.None;

    private static void OnActivityStopped(Activity activity)
    {
        if (Current.Value is not { } scope)
            return;

        lock (scope)
        {
            if (scope._disposed)
                return;

            if (activity.OperationName == Request)
            {
                if (scope._connections is not { } connections)
                    return;

                foreach (var link in activity.Links)
                {
                    // .NET links pooled requests too. Only setups observed within this send count.
                    if (connections.Remove(link.Context, out var measured))
                        scope.Durations = new(scope.Durations.Dns + measured.Dns,
                            scope.Durations.Tcp + measured.Tcp, scope.Durations.Tls + measured.Tls);
                }
            }
            else if (activity.OperationName == Setup && activity.Status != ActivityStatusCode.Error &&
                     activity.GetCustomProperty(PhasesKey) is ConnectionPhases setup)
            {
                (scope._connections ??= new())[activity.Context] = setup;
            }
            else if (activity.Parent?.GetCustomProperty(PhasesKey) is ConnectionPhases phases)
            {
                if (activity.OperationName == DnsLookup)
                    phases.Dns += activity.Duration.TotalMilliseconds;
                else if (activity.OperationName == SocketConnect && activity.GetTagItem("network.transport") is "tcp")
                    phases.Tcp += activity.Duration.TotalMilliseconds;
            }
        }
    }

    public void Dispose()
    {
        lock (this)
        {
            _disposed = true;
            _connections?.Clear();
        }
        Current.Value = _previous;
    }

    private sealed class ConnectionPhases
    {
        public double Dns, Tcp, Tls;
        public DateTime? HandshakeStart;
    }

    // The .NET 11.0 TLS activity may end before the handshake does. Pair the runtime's actual start/stop events.
    private sealed class TlsHandshakeListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Net.Security")
                EnableEvents(source, EventLevel.Informational);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (Current.Value is not { } scope ||
                e.EventName is not ("HandshakeStart" or "HandshakeStop"))
                return;

            var activity = Activity.Current;
            while (activity != null && activity.OperationName != Setup)
                activity = activity.Parent;
            if (activity?.GetCustomProperty(PhasesKey) is not ConnectionPhases phases)
                return;

            lock (scope)
            {
                if (scope._disposed)
                    return;
                if (e.EventName == "HandshakeStart" && e.Payload is { Count: > 0 } payload && payload[0] is false)
                    phases.HandshakeStart = e.TimeStamp;
                else if (e.EventName == "HandshakeStop" && phases.HandshakeStart is { } start)
                {
                    phases.Tls += Math.Max(0, (e.TimeStamp - start).TotalMilliseconds);
                    phases.HandshakeStart = null;
                }
            }
        }
    }
}
