using System.Net;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.Logger;
using LPS.Infrastructure.PlaceHolderService;
using LPS.Infrastructure.PlaceHolderService.Methods;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using LPS.Infrastructure.VariableServices.VariableHolders;
using LPS.UI.Common.DTOs;
using LPS.UI.Core.BuildServices.LPSIteration;
using LPS.UI.Core.Web.Models;
using Microsoft.Extensions.Logging;
using DomainLogger = LPS.Domain.Common.Interfaces.ILogger;
using LPS.Domain.LPSRequest.LPSHttpRequest;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceSequenceRequestService(
    IWorkspaceRequestService sender,
    Microsoft.Extensions.Logging.ILogger<WorkspaceSequenceRequestService> diagnostics) : IWorkspaceSequenceRequestService
{
    public async Task<IReadOnlyList<WorkspaceRequestResult>> SendAsync(HttpIterationDto iteration, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(iteration);
        if (iteration.HttpRequests == null)
            throw new ArgumentException("Choose an ordered iteration to test a sequence.");
        if (!string.IsNullOrWhiteSpace(iteration.SkipIf) || iteration.Before?.Count > 0 || iteration.After?.Count > 0 ||
            iteration.HttpRequests.Any(request => request != null &&
                (request.Retry != null || !string.IsNullOrWhiteSpace(request.SkipIf) || request.Before?.Count > 0 || request.After?.Count > 0)))
            throw new ArgumentException("Test sequence sends each page once with capture bindings. Use Run test for retries, conditions, and before/after expressions.");
        var validation = new LPSValidators.IterationValidator(iteration).Validate();
        if (!validation.IsValid)
            throw new FluentValidation.ValidationException(validation.Errors);
        var logger = new PreviewLogger(diagnostics);
        var operation = new RuntimeOperationIdProvider();
        var sessions = new SessionManager(operation, logger);
        var variables = new VariableManager(operation, logger);
        var resolver = new PlaceholderResolverService(
            new PlaceholderProcessor(Array.Empty<IPlaceholderMethod>(), sessions, variables, operation, logger), operation, logger);
        var session = Guid.NewGuid().ToString("N");
        var results = new List<WorkspaceRequestResult>();
        async Task<string> resolve(string value)
        {
            var resolved = await resolver.ResolvePlaceholdersAsync<string>(value, session, token);
            if (resolved?.Contains("${", StringComparison.Ordinal) == true)
                throw new ArgumentException("A binding is unresolved. Capture its value in a preceding page, or use Run test for plan variables and expressions.");
            return resolved;
        }
        try
        {
            var requests = IterationRequests.Resolve(iteration, null);
            for (var index = 0; index < requests.Count; index++)
            {
                var request = requests[index];
                var url = await resolve(iteration.HttpRequests[index].URL);
                var baseUrl = RequestSequenceUrl.IsAbsolute(url) ? null : await resolve(iteration.BaseUrl);
                request.URL = new RequestSequenceUrl(baseUrl, url).Url;
                request.HttpMethod = await resolve(request.HttpMethod);
                request.HttpVersion = await resolve(request.HttpVersion);
                request.ClientCertificatePath = await resolve(request.ClientCertificatePath);
                request.ClientCertificatePassword = await resolve(request.ClientCertificatePassword);
                request.HttpHeaders ??= [];
                foreach (var key in request.HttpHeaders.Keys.ToArray())
                    request.HttpHeaders[key] = await resolve(request.HttpHeaders[key]);
                if (request.Payload != null)
                {
                    request.Payload.Raw = await resolve(request.Payload.Raw);
                    request.Payload.File = await resolve(request.Payload.File);
                    if (request.Payload.Multipart != null)
                    {
                        foreach (var field in request.Payload.Multipart.Fields)
                        {
                            field.Name = await resolve(field.Name);
                            field.Value = await resolve(field.Value);
                            field.ContentType = await resolve(field.ContentType);
                        }
                        foreach (var file in request.Payload.Multipart.Files)
                        {
                            file.Name = await resolve(file.Name);
                            file.Path = await resolve(file.Path);
                            file.ContentType = await resolve(file.ContentType);
                        }
                    }
                }
                var response = await sender.SendAsync(request, token);
                results.Add(response);
                if (request.Capture != null)
                {
                    if (response.Truncated)
                        throw new ArgumentException("The response exceeds the preview capture limit of 1 MiB. Use Run test to capture the complete response.");
                    var capture = request.Capture;
                    var typeName = capture.As;
                    if (string.IsNullOrWhiteSpace(typeName))
                    {
                        var contentType = response.Headers.FirstOrDefault(header => header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault() ?? "";
                        typeName = contentType.Contains("json", StringComparison.OrdinalIgnoreCase) ? "Json" :
                            contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ? "Xml" :
                            contentType.Contains("csv", StringComparison.OrdinalIgnoreCase) ? "Csv" : "String";
                    }
                    if (!typeName.TryToVariableType(out var type))
                        throw new ArgumentException($"Unsupported capture type '{typeName}'.");
                    var body = (IStringVariableHolder)await new StringVariableHolder.VMaintainer(resolver, logger, operation)
                        .WithType(type).WithPattern(capture.Regex).WithRawValue(response.Body).UpdateAsync(token);
                    var holder = await new HttpResponseVariableHolder.VMaintainer(resolver, logger, operation)
                        .WithBody(body).WithStatusCode((HttpStatusCode)response.StatusCode).WithStatusReason(response.ReasonPhrase)
                        .WithHeaders(response.Headers.ToDictionary(header => header.Key, header => (IEnumerable<string>)header.Value))
                        .UpdateAsync(token);
                    // Even global captures are confined to this preview; preview must not alter a load run's variables.
                    await sessions.PutVariableAsync(session, capture.To, holder, token);
                }
            }
            return results;
        }
        finally
        {
            sessions.CleanupSession(session);
        }
    }

    private sealed class PreviewLogger(Microsoft.Extensions.Logging.ILogger diagnostics) : DomainLogger
    {
        public void Log(string eventId, string message, LPSLoggingLevel level, CancellationToken token = default)
            => Log(message, level, token);
        public void Log(string message, LPSLoggingLevel level, CancellationToken token = default)
            => diagnostics.Log(level switch
            {
                LPSLoggingLevel.Verbose => LogLevel.Debug,
                LPSLoggingLevel.Information => LogLevel.Information,
                LPSLoggingLevel.Warning => LogLevel.Warning,
                LPSLoggingLevel.Error => LogLevel.Error,
                _ => LogLevel.Critical
            }, "{Message}", message);
        public Task LogAsync(string eventId, string message, LPSLoggingLevel level, CancellationToken token = default)
        {
            Log(eventId, message, level, token);
            return Task.CompletedTask;
        }
        public Task LogAsync(string message, LPSLoggingLevel level, CancellationToken token = default)
            => LogAsync("", message, level, token);
        public void Flush() { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
