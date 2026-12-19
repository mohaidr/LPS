using System;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Interfaces;

namespace LPS.Domain
{

    public partial class HttpRequest
    {
        public class ExecuteCommand(IClientService<HttpRequest, HttpResponse> httpClientService,
            ISkippedRequestReporter skippedRequestReporter,
            ILogger logger,
            IWatchdog watchdog,
            IRuntimeOperationIdProvider runtimeOperationIdProvider,
            IExpressionEvaluator ifEvaluator) : IAsyncCommand<HttpRequest>
        {
            private readonly IClientService<HttpRequest, HttpResponse> _httpClientService = httpClientService;
            private readonly ISkippedRequestReporter _skippedRequestReporter = skippedRequestReporter;
            public IClientService<HttpRequest, HttpResponse> HttpClientService => _httpClientService;
            readonly ILogger _logger = logger;
            readonly IWatchdog _watchdog = watchdog;
            readonly IRuntimeOperationIdProvider _runtimeOperationIdProvider = runtimeOperationIdProvider;
            private readonly Executor _executor = new(ifEvaluator, logger, runtimeOperationIdProvider);
            private CommandExecutionStatus _executionStatus;
            public CommandExecutionStatus Status => _executionStatus;
            async public Task ExecuteAsync(HttpRequest entity, CancellationToken token)
            {
                try
                {
                    if (entity == null)
                    {
                        _logger.Log(_runtimeOperationIdProvider.OperationId, "HttpRequest Entity Must Have a Value", LPSLoggingLevel.Error);
                        throw new ArgumentNullException(nameof(entity));
                    }
                    entity._logger = this._logger;
                    entity._watchdog = this._watchdog;
                    entity._runtimeOperationIdProvider = this._runtimeOperationIdProvider;

                    _executionStatus = CommandExecutionStatus.Ongoing;
                    var status = await _executor.ExecuteAsync(entity, _httpClientService.SessionId,
                        (attempt, cancellation) => SendAsync(entity, attempt, cancellation), token);
                    if (status == CommandExecutionStatus.Skipped)
                    {
                        await _skippedRequestReporter.ReportSkippedRequestAsync(entity.Id, token);

                        await _logger.LogAsync(_runtimeOperationIdProvider.OperationId, $"Client: {_httpClientService.SessionId} - Request ID: {entity.Id} - Request: '{entity.Name}' - Skipped because the condition '{entity.SkipIf}' evaluated to true. No request sent.", LPSLoggingLevel.Warning, token);
                        _executionStatus = CommandExecutionStatus.Skipped;
                        return;
                    }

                    _executionStatus = status;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _executionStatus = CommandExecutionStatus.Failed;
                    await _logger.LogAsync(_runtimeOperationIdProvider.OperationId,
                        $"Client: {_httpClientService?.SessionId} - Request ID: {entity?.Id} - Request: '{entity?.Name}' - Execution failed. {exception}",
                        LPSLoggingLevel.Error, token);
                }
            }

            private async Task<HttpResponse> SendAsync(HttpRequest entity, int attempt, CancellationToken token)
            {
                await _watchdog.BalanceAsync(entity.Url.HostName, token);
                if (_httpClientService == null)
                {
                    throw new InvalidOperationException("Http Client Is Not Defined");
                }

                return _httpClientService is IRequestAttemptClientService<HttpRequest, HttpResponse> attempts
                    ? await attempts.SendAsync(entity, attempt, token)
                    : await _httpClientService.SendAsync(entity, token);
            }
        }
    }
}
