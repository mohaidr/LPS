using LPS.Domain;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Domain.Domain.Common.Interfaces;
using LPS.Infrastructure.Common.Interfaces;
using LPS.Infrastructure.Monitoring.Metrics;
using LPS.Protos.Shared;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain.Common.Interfaces;

namespace LPS.Infrastructure.Monitoring.Status
{
    // The last update we need here, is if this is a worker, then we should call the service on the master
    public class IterationStatusMonitor : IIterationStatusMonitor
    {
        private readonly ITerminationCheckerService _terminationChecker;
        private readonly IIterationFailureEvaluator _iterationFailureEvaluator;
        private readonly CancellationTokenSource _globalCts;
        private readonly ICommandStatusMonitor<HttpIteration> _commandStatusMonitor;
        private readonly ILiveMetricDataStore _metricDataStore;
        private readonly ILogger _logger;
        private readonly IMetricsService _metricsService;

        // Cache only terminal statuses: Skipped, Failed, Success, Terminated
        private static readonly ConcurrentDictionary<Guid, EntityExecutionStatus> _terminalStatusCache = new();

        public IterationStatusMonitor(
            ITerminationCheckerService terminationChecker,
            IIterationFailureEvaluator iterationFailureEvaluator,
            ICommandStatusMonitor<HttpIteration> commandStatusMonitor,
            ILiveMetricDataStore metricDataStore,
            CancellationTokenSource globalCts,
            ILogger logger,
            IMetricsService metricsService)
        {
            _terminationChecker = terminationChecker;
            _iterationFailureEvaluator = iterationFailureEvaluator;
            _commandStatusMonitor = commandStatusMonitor;
            _metricDataStore = metricDataStore;
            _globalCts = globalCts;
            _logger = logger;
            _metricsService = metricsService ?? throw new ArgumentNullException(nameof(metricsService));
        }

        public async ValueTask<EntityExecutionStatus> GetTerminalStatusAsync(HttpIteration httpIteration, CancellationToken token = default)
        {
            // 1) If we already know this iteration's terminal status, return it immediately.
            if (TryGetCachedTerminal(httpIteration, out var cached))
                return cached;

            // 2) Evaluate "Terminated" first - this can happen at any time during execution
            if (await _terminationChecker.IsTerminationRequiredAsync(httpIteration, token))
                return CacheAndReturn(httpIteration, EntityExecutionStatus.Terminated);

            // 3) Aggregate command statuses to determine current state
            var commandsStatuses = await _commandStatusMonitor.QueryAsync(httpIteration);
            var anyOngoing = commandsStatuses.Any(status => status == CommandExecutionStatus.Ongoing);
            var anyScheduled = commandsStatuses.Any(status => status == CommandExecutionStatus.Scheduled);
            var allTerminal = !anyOngoing && !anyScheduled;



            // Ongoing (not terminal)
            if (anyOngoing
                && !_globalCts.IsCancellationRequested)
            {
                return EntityExecutionStatus.Ongoing;
            }

            // Scheduled (not terminal)
            if (commandsStatuses.Count != 0
                && commandsStatuses.All(status => status == CommandExecutionStatus.Scheduled)
                && !_globalCts.IsCancellationRequested)
                return EntityExecutionStatus.Scheduled;

            // OngingScehduled (not terminal)
            if (commandsStatuses.Any(status => status == CommandExecutionStatus.Scheduled) &&
                commandsStatuses.Any(status => status != CommandExecutionStatus.Scheduled) &&
                !_globalCts.IsCancellationRequested)
                return EntityExecutionStatus.OngingScehduled;

            // NotStarted (not terminal)
            if (!commandsStatuses.Any() && !_globalCts.IsCancellationRequested)
                return EntityExecutionStatus.NotStarted;

            // Cancelled (not in terminal-cache list by requirement)
            if (_globalCts.IsCancellationRequested)
                return CacheAndReturn(httpIteration, EntityExecutionStatus.Cancelled);

            // 4) All commands are terminal - finalize metrics before evaluating and caching terminal status.
            // Explicit check ensures this block only runs when all commands are terminal,
            // regardless of code ordering above
            if (allTerminal)
            {
                try
                {
                    await _metricsService.FinalizeIterationMetricsAsync(httpIteration.Id, token);
                    if (commandsStatuses.Any(status => status == CommandExecutionStatus.Failed) ||
                        await _iterationFailureEvaluator.EvaluateFailureAsync(httpIteration, token))
                        return CacheAndReturn(httpIteration, EntityExecutionStatus.Failed);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    await _logger.LogAsync($"Final metrics or failure evaluation for iteration '{httpIteration.Name}' failed: {exception}",
                        LPSLoggingLevel.Error, token);
                    return CacheAndReturn(httpIteration, EntityExecutionStatus.Failed);
                }
            }

            // Skipped (all skipped) -> terminal
            if (commandsStatuses.Count != 0 && commandsStatuses.All(status => status == CommandExecutionStatus.Skipped))
                return CacheAndReturn(httpIteration, EntityExecutionStatus.Skipped);


            // Request-level skip semantics: if all attempted requests were skipped and
            // the iteration has fully completed, surface as terminal Skipped.
            // While still running, skipped requests are visible only as a cumulative metric
            // on the dashboard - the iteration itself remains Ongoing.
            if (allTerminal && _metricDataStore.TryGetLatest(httpIteration.Id, LPSMetricType.Throughput, out ThroughputMetricSnapshot throughputSnapshot))
            {
                var sent = throughputSnapshot.RequestsCount;
                var skipped = throughputSnapshot.SkippedRequestsCount;
                var attempted = sent + skipped;

                if (attempted > 0 && skipped == attempted)
                    return CacheAndReturn(httpIteration, EntityExecutionStatus.Skipped);
            }

            // Success -> terminal (only if all commands are terminal)
            if (allTerminal)
                return CacheAndReturn(httpIteration, EntityExecutionStatus.Success);



            // Fallback: should not normally reach here, but return Ongoing as safe default
            return EntityExecutionStatus.Ongoing;
        }

        public async Task<bool> IsTerminatedAsync(HttpIteration httpIteration, CancellationToken token = default)
        {
            // If cached terminal exists and it is Terminated, short-circuit.
            if (TryGetCachedTerminal(httpIteration, out var cached))
                return cached == EntityExecutionStatus.Terminated;

            return await _terminationChecker.IsTerminationRequiredAsync(httpIteration, token);
        }

        public async Task<bool> IsFailedAsync(HttpIteration httpIteration, CancellationToken token = default)
        {
            // If cached terminal exists and it is Failed, short-circuit.
            if (TryGetCachedTerminal(httpIteration, out var cached))
                return cached == EntityExecutionStatus.Failed;

            return await GetTerminalStatusAsync(httpIteration, token) == EntityExecutionStatus.Failed;
        }

        public bool IsCancelled(HttpIteration httpIteration)
        {
            // Cancelled is not considered a terminal-cache status.
            return _globalCts.IsCancellationRequested;
        }

        // ---------- Helpers ----------

        private static bool IsTerminalStatus(EntityExecutionStatus status) => status.IsTerminal();

        private static bool TryGetCachedTerminal(HttpIteration httpIteration, out EntityExecutionStatus status)
        {
            if (httpIteration == null) throw new ArgumentNullException(nameof(httpIteration));
            return _terminalStatusCache.TryGetValue(httpIteration.Id, out status);
        }

        private static EntityExecutionStatus CacheAndReturn(HttpIteration httpIteration, EntityExecutionStatus status)
        {
            if (IsTerminalStatus(status))
            {
                // Upsert the terminal status for this iteration id
                _terminalStatusCache[httpIteration.Id] = status;
            }
            return status;
        }
    }
}
