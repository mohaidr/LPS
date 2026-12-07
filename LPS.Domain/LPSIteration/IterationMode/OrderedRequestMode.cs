using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Interfaces;
using ModeKind = LPS.Domain.Domain.Common.Enums.IterationMode;

namespace LPS.Domain.LPSRun.IterationMode
{
    internal sealed class OrderedRequestMode(
        HttpIteration iteration,
        HttpRequest.ExecuteCommand command,
        IIterationStatusMonitor status,
        IMetricsDataMonitor metrics) : IIterationModeService
    {
        public async Task<int> ExecuteAsync(CancellationToken token)
        {
            var elapsed = Stopwatch.StartNew();
            var count = 0;
            var batched = iteration.Mode is ModeKind.CRB or ModeKind.CB or ModeKind.DCB;
            var limit = iteration.Mode is ModeKind.R or ModeKind.CRB ? iteration.RequestCount.Value : int.MaxValue;
            var batchSize = batched ? iteration.BatchSize.Value : 1;
            bool withinDuration() => iteration.Mode is not (ModeKind.D or ModeKind.DCB) ||
                elapsed.Elapsed.TotalSeconds < iteration.Duration.Value;

            while (count < limit && withinDuration() && !await status.IsTerminatedAsync(iteration, token))
            {
                token.ThrowIfCancellationRequested();
                var batchStarted = Stopwatch.GetTimestamp();
                for (var index = 0; index < batchSize && count < limit && withinDuration(); index++)
                {
                    if (await status.IsTerminatedAsync(iteration, token))
                        return count;
                    token.ThrowIfCancellationRequested();
                    await metrics.RecordSequenceStartedAsync(iteration, token);
                    var sequenceStarted = Stopwatch.GetTimestamp();
                    var completed = false;
                    try
                    {
                        foreach (var request in iteration.HttpRequests)
                        {
                            token.ThrowIfCancellationRequested();
                            if (await status.IsTerminatedAsync(iteration, token))
                                return count;
                            await command.ExecuteAsync(request, token);
                        }
                        completed = true;
                        count++;
                    }
                    finally
                    {
                        await metrics.RecordSequenceFinishedAsync(iteration,
                            Stopwatch.GetElapsedTime(sequenceStarted).TotalMilliseconds, completed, CancellationToken.None);
                    }
                }
                if (batched && count < limit && withinDuration() && !await status.IsTerminatedAsync(iteration, token))
                {
                    var delay = iteration.MaximizeThroughput
                        ? Math.Max(0, iteration.CoolDownTime.Value - Stopwatch.GetElapsedTime(batchStarted).TotalMilliseconds)
                        : iteration.CoolDownTime.Value;
                    await Task.Delay(TimeSpan.FromMilliseconds(delay), token);
                }
            }
            token.ThrowIfCancellationRequested();
            return count;
        }
    }
}
