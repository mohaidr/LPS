using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Common;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.EventSources;
using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LPS.Infrastructure.Monitoring.Metrics
{
    public abstract class BaseMetricAggregator(HttpIteration httpIteration, ILogger logger, IRuntimeOperationIdProvider runtimeOperationIdProvider, ILiveMetricDataStore metricDataStore, HttpRequest pageRequest = null) : IMetricAggregator
    {
        protected static readonly JsonSerializerOptions MetricJsonSerializerOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };

        protected HttpIteration _httpIteration = httpIteration;
        protected HttpRequest MetricRequest { get; } = pageRequest ?? httpIteration.HttpRequest;
        protected Guid MetricId { get; } = pageRequest?.Id ?? httpIteration.Id;
        protected bool IsPage { get; } = pageRequest != null;
        protected abstract IMetricShapshot Snapshot { get; }
        protected ILogger _logger = logger;
        protected IRuntimeOperationIdProvider _runtimeOperationIdProvider = runtimeOperationIdProvider;
        protected ILiveMetricDataStore _metricDataStore = metricDataStore;
        public HttpIteration HttpIteration => _httpIteration;

        public abstract LPSMetricType MetricType { get; }

        protected async Task PublishAsync(HttpMetricSnapshot snapshot, IMetricsVariableService variables, string roundName, string metricName, CancellationToken token)
        {
            if (IsPage)
                snapshot.PageId = MetricId;
            else
                await variables.PutMetricAsync(roundName, _httpIteration.Name, metricName,
                    JsonSerializer.Serialize(snapshot, MetricJsonSerializerOptions), token);
            await _metricDataStore.PushAsync(_httpIteration, snapshot, token);
        }

        public string Stringify()
        {
            try
            {
                return SerializationHelper.Serialize(Snapshot);
            }
            catch (Exception ex)
            {
                return string.Empty;
            }
        }

        public async ValueTask<IMetricShapshot> GetSnapshotAsync(CancellationToken token)
        {
            if (Snapshot != null)
            {
                return Snapshot;
            }
            else
            {
                await _logger?.LogAsync(_runtimeOperationIdProvider.OperationId ?? "0000-0000-0000-0000", $"Dimension set is empty", LPSLoggingLevel.Error, token);
                throw new InvalidOperationException("Dimension set is empty");
            }
        }

        public async ValueTask<TDimensionSet> GetSnapshotAsync<TDimensionSet>(CancellationToken token) where TDimensionSet : IMetricShapshot
        {
            if (Snapshot is TDimensionSet dimensionSet)
            {
                return dimensionSet;
            }
            else
            {
                await _logger?.LogAsync(_runtimeOperationIdProvider.OperationId ?? "0000-0000-0000-0000", $"Dimension set of type {typeof(TDimensionSet)} is not supported", LPSLoggingLevel.Error, token);
                throw new InvalidCastException($"Dimension set of type {typeof(TDimensionSet)} is not supported");
            }
        }
    }
}
