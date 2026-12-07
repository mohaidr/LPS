# Metrics Monitoring Architecture

## Overview

The metrics monitoring system collects, aggregates, and pushes real-time metrics to the dashboard during load test execution.

## Ordered Request Sequences (Pages)

Explicit `httpRequests` sequences retain the iteration's aggregate metrics and
iteration-level rules. Each HTTP step additionally appears in the ordered `pages`
array on cumulative/windowed dashboard snapshots and saved history. The supported
single-page `httpRequest` shorthand and older history omit `pages` and `sequence`.
Aggregate calculations and publication cadence remain unchanged. Dashboard
selection defaults to the existing iteration/All pages view; individual pages
are opt-in detail views, not replacement aggregate KPIs. Sequence statistics are
additive backend telemetry and do not replace the displayed HTTP request count.

Each page carries `pageId` (stable request ID), zero-based `pageIndex`, `pageName`
(configured request name or `Page N`), `targetUrl`, `httpMethod`, and `httpVersion`.
Its `throughput`, `duration`, `responseCodes`, and `dataTransmission` use the same
metric shapes as the parent snapshot. Unobserved cumulative page timings are null.
The live metrics API instead uses the existing `connectionMetrics`, `timeMetrics`,
`responseBreakDownMetrics`, and `dataTransmissionMetrics` fields within each page.
Subscribe to the iteration's existing SignalR events to receive its complete page
array; pages are not independent iteration entities. The live API also includes
cumulative `sequence` statistics when the iteration is registered for collection.

`RequestCount` and `BatchSize` configure sequence repetitions. Metric
`throughput.requestsCount` still counts actual HTTP attempts, including retries.
Each observation contributes once to the parent and once to its matching page;
host counters count the attempt only once. Do not sum parent and page counts
together. A per-iteration attribution gate keeps concurrent observations and
window boundaries consistent across the parent/page aggregates. Page aggregation
does not republish the parent's rule variables or shared event counters.
Page timing collectors have no EventSource: all shared counter writes, including
TCP-handshake timing, remain parent-only. A telemetry update must not manufacture
an HTTP failure after a successful response has already been recorded.
Final cumulative collection refreshes parent transmission from its current byte
counters and reconciled request count, so short runs retain their last bytes and
per-request averages. This local snapshot refresh does not publish live metrics
or rule variables, and regular transmission publishing keeps its existing cadence.

Pages can target independent HTTP(S) origins. Iteration aggregates include only
their own pages across those origins; host counts, timings, codes, and transfers
use the actual resolved request origin. Host response events carry the request ID
so success/failure classification uses that request's iteration rules, including
custom error status codes and dynamically captured target URLs. Worker IDs are
translated through entity discovery on the master. Master and workers must use
matching builds; missing response request IDs fail explicitly rather than mix
unattributed results with host-local outcomes. Whole URL bindings remain bindings
in page metadata, and the UI omits a host count when any page's origin is unknown.

The domain-owned `IMetricsDataMonitor.RecordSequenceStartedAsync` and
`RecordSequenceFinishedAsync` port reports repetition lifecycle separately from
HTTP observations. The `sequence` object contains `startedCount`, `completedCount`,
`interruptedCount`, and full-sequence `duration` statistics (count, sum, average,
min/max, and percentiles). Interrupted repetitions also contribute elapsed time;
completion does not imply every HTTP response succeeded. Cumulative statistics
span the run; windowed statistics reset at each boundary, with duration attributed
to the window where the repetition ends.

InfluxDB keeps existing parent measurement names unchanged. Page observations use
separate `cumulative_page_*` and `windowed_page_*` measurements tagged with
`page_id`, `page_index`, and `page_name`. Sequence totals use
`cumulative_sequences` and `windowed_sequences`, preventing existing queries
from summing the same observations twice. Distributed workers match each page by
ordered position, even when local request IDs differ; page zero retains the
existing iteration discovery name so iteration monitoring remains compatible.
The gRPC live query accepts an optional `pageId`; omitting it keeps parent-only
results. SignalR dispatch uses the union of iteration/all groups to deliver each
snapshot only once to a client subscribed to both.

## Flow

1. **Coordinators start**
   - `WindowedMetricsCoordinator` and `CumulativeMetricsCoordinator` are singletons that run timers (configured intervals)

2. **Aggregators are created on schedule using `MetricsDataMonitor.TryRegisterAsync`**
   - Called when an iteration is scheduled to run
   - Creates 4 cumulative aggregators + 4 windowed aggregators per iteration
   - Aggregators: Duration, Throughput, ResponseCode, DataTransmission

3. **TryRegisterAsync creates collectors (one windowed + one cumulative per iteration)**
   - Each collector subscribes to its coordinator's event
   - Collectors are wired up with their respective aggregators
   - Both collectors read directly from aggregators (consistent pattern):
     - **Cumulative collector**: Reads from cumulative aggregators via `GetCumulativeData()` (does NOT reset)
     - **Windowed collector**: Reads from windowed aggregators via `GetWindowDataAndReset()` (resets after read)

4. **During execution, the client pushes data to the aggregators**
   - HTTP client calls aggregator methods after each request
   - Cumulative aggregators also write to `LiveMetricDataStore` for real-time queries (UI, gRPC)
   - Windowed aggregators keep data in memory only

5. **Coordinator fires event → subscribed collectors push data to the queue**
   - Coordinator timer fires → `OnWindowClosed` / `OnPushInterval` event
   - All subscribed collectors receive the event
   - Each collector reads from its aggregators and builds a snapshot
   - Snapshot is pushed to its queue

6. **Pushers consume from queue and push to dashboard via SignalR**
   - `WindowedMetricsPusher` and `CumulativeMetricsPusher` consume from queues
   - Push snapshots to SignalR hub → connected dashboard clients

## Key Components

| Component | Location | Purpose |
|-----------|----------|---------|
| `MetricsDataMonitor` | MetricsServices/ | Entry point for registration, wires aggregators to collectors |
| `MetricAggregatorFactory` | MetricsServices/ | Creates and caches aggregators |
| `WindowedMetricsCoordinator` | Windowed/ | Timer for windowed collection |
| `CumulativeMetricsCoordinator` | Cumulative/ | Timer for cumulative collection |
| `WindowedIterationMetricsCollector` | Windowed/ | Collects windowed data from aggregators per iteration |
| `CumulativeIterationMetricsCollector` | Cumulative/ | Collects cumulative data from aggregators per iteration |
| `LiveMetricDataStore` | MetricsServices/ | Real-time metric store for UI/gRPC queries (reduced capacity: 256) |
| `HistoricalWindowedMetricDataStore` | Windowed/ | Stores windowed snapshots history |
| `*MetricsPusher` | Windowed/ & Cumulative/ | Push to SignalR |

## Data Flow Diagram

```
HTTP Client
    │
    ▼
Aggregators (Cumulative + Windowed)
    │                         │
    │ (cumulative)            │ (windowed - in memory)
    │                         │
    ├──► LiveMetricDataStore  │   (for real-time UI/gRPC queries)
    │    (reduced capacity)   │
    │                         │
    └────────┬────────────────┘
             │
             ▼
      Collectors (per iteration)
      - Read from aggregators directly
      - Cumulative: GetCumulativeData() (no reset)
      - Windowed: GetWindowDataAndReset() (resets)
             │
             │ ◄── Coordinator fires event
             ▼
         Queues
             │
             ▼
         Pushers
             │
             ▼
    Dashboard (SignalR)
```

## Real-Time Query Services

Services that need instant access to metrics use `ILiveMetricDataStore`:
- `MetricsUiService` - TUI display
- `MetricsQueryGrpcService` - Worker-to-master sync
- `ThroughputMetricAggregator` - Cross-metric dependency (reads ResponseCode data)

These services continue to work with immediate updates from cumulative aggregators.

## Design Rationale

### Why Two Stores?

1. **LiveMetricDataStore** (formerly MetricDataStoreService):
   - Provides real-time access to the latest metrics
   - Used by UI, gRPC queries, and cross-metric dependencies
   - Reduced capacity (256 per metric type) - only needs recent history
   - Updated immediately on every aggregator update

2. **HistoricalWindowedMetricDataStore**:
   - Stores windowed snapshots for historical viewing
   - Only updated on window close events

### Why Collectors Read from Aggregators Directly?

Both `WindowedIterationMetricsCollector` and `CumulativeIterationMetricsCollector` now follow the same pattern:
- They receive aggregator references via property injection
- They call aggregator methods (`GetWindowDataAndReset()` or `GetCumulativeData()`) on coordinator events
- This ensures:
  - Consistent architecture
  - No stale data issues
  - Clear separation of concerns
