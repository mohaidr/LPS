#nullable enable
using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Domain.Domain.Common.Interfaces;

namespace LPS.Domain
{
    public partial class HttpRequest
    {
        public sealed class Executor(
            IExpressionEvaluator evaluator,
            ILogger logger,
            IRuntimeOperationIdProvider operation)
        {
            public async Task<CommandExecutionStatus> ExecuteAsync(
                HttpRequest request,
                string sessionId,
                Func<int, CancellationToken, Task<HttpResponse>> sendAttempt,
                CancellationToken token)
            {
                ArgumentNullException.ThrowIfNull(request);
                ArgumentNullException.ThrowIfNull(sendAttempt);
                if (!request.IsValid)
                    throw new ArgumentException("HttpRequest must be valid before execution.", nameof(request));
                token.ThrowIfCancellationRequested();

                await evaluator.RunExpressionsAsync(request.Before, sessionId, token);
                var skipped = await evaluator.EvaluateAsync(request.SkipIf, sessionId, token);
                token.ThrowIfCancellationRequested();
                if (skipped)
                    return CommandExecutionStatus.Skipped;

                await request.ApplyThinkTimeAsync(token);

                ExceptionDispatchInfo? failure = null;
                int attempt = 0;
                while (true)
                {
                    attempt++;
                    if (logger.IsEnabled(LPSLoggingLevel.Verbose))
                        await logger.LogAsync(operation.OperationId,
                            $"Client: {sessionId} - Request ID: {request.Id} - Request: '{request.Name}' - Attempt: {attempt} - Starting request.",
                            LPSLoggingLevel.Verbose, token);
                    try
                    {
                        var response = await sendAttempt(attempt, token);
                        request.HasFailed = !response.IsSuccessStatusCode;
                        failure = null;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        request.HasFailed = true;
                        throw;
                    }
                    catch (Exception exception)
                    {
                        request.HasFailed = true;
                        failure = ExceptionDispatchInfo.Capture(exception);
                    }
                    token.ThrowIfCancellationRequested();
                    if (logger.IsEnabled(LPSLoggingLevel.Verbose))
                        await logger.LogAsync(operation.OperationId,
                            $"Client: {sessionId} - Request ID: {request.Id} - Request: '{request.Name}' - Attempt: {attempt} - {(request.HasFailed ? "Failed" : "Succeeded")}.",
                            LPSLoggingLevel.Verbose, token);

                    bool shouldRetry = await ShouldRetryAsync(request, sessionId, token);
                    bool hasRetriesLeft = attempt <= (request.Retry?.MaxRetries ?? 0);
                    if (!shouldRetry || !hasRetriesLeft)
                        break;

                    int delayInMs = CalculateRetryDelayInMs(request, attempt);
                    await logger.LogAsync(operation.OperationId,
                        $"Client: {sessionId} - Request ID: {request.Id} - Request: '{request.Name}' - Attempt: {attempt} - RetryIf evaluated to true. Retrying attempt {attempt + 1} in {delayInMs} ms.",
                        LPSLoggingLevel.Warning, token);
                    await Task.Delay(delayInMs, token);
                }

                token.ThrowIfCancellationRequested();
                await evaluator.RunExpressionsAsync(request.After, sessionId, token);
                token.ThrowIfCancellationRequested();
                failure?.Throw();
                return request.HasFailed ? CommandExecutionStatus.Failed : CommandExecutionStatus.Completed;
            }

            private async Task<bool> ShouldRetryAsync(HttpRequest request, string sessionId, CancellationToken token)
            {
                string? stopIf = request.Retry?.StopIf;
                if (!string.IsNullOrWhiteSpace(stopIf))
                {
                    if (await evaluator.EvaluateAsync(stopIf, sessionId, token))
                    {
                        await logger.LogAsync(operation.OperationId,
                            $"Retries for URL {request.Url.Url} were stopped because stopIf condition '{stopIf}' evaluated to true.",
                            LPSLoggingLevel.Verbose, token);
                        return false;
                    }
                }

                if ((request.Retry?.MaxRetries ?? 0) <= 0)
                    return false;

                string? retryIf = request.Retry?.If;
                return string.IsNullOrWhiteSpace(retryIf)
                    || await evaluator.EvaluateAsync(retryIf, sessionId, token);
            }

            private static int CalculateRetryDelayInMs(HttpRequest request, int retryAttempt)
            {
                RetryDelayStrategy strategy = request.Retry?.Strategy ?? RetryDelayStrategy.Fixed;
                int delay = request.Retry?.DelayInMs ?? 100;
                if (strategy == RetryDelayStrategy.Fixed)
                    return delay;

                int exponent = Math.Max(0, retryAttempt - 1);
                double rawDelay = Math.Min(int.MaxValue, delay * Math.Pow(2, exponent));
                return request.Retry?.MaxDelayInMs is { } maximum
                    ? (int)Math.Min(maximum, rawDelay)
                    : (int)rawDelay;
            }
        }
    }
}
