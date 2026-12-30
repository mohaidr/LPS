using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AutoMapper;
using FluentValidation;
using FluentValidation.Results;
using LPS.AutoMapper;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Extensions;
using LPS.Domain.Domain.Common.Interfaces;
using LPS.Domain.LPSFlow.LPSHandlers;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Infrastructure.Caching;
using LPS.Infrastructure.Logger;
using LPS.Infrastructure.Nodes;
using LPS.Infrastructure.LPSClients;
using LPS.Infrastructure.LPSClients.Certificates;
using LPS.Infrastructure.LPSClients.HeaderServices;
using LPS.Infrastructure.LPSClients.MessageServices;
using LPS.Infrastructure.LPSClients.ResponseService;
using LPS.Infrastructure.LPSClients.SampleResponseServices;
using LPS.Infrastructure.LPSClients.SessionManager;
using LPS.Infrastructure.LPSClients.URLServices;
using LPS.Infrastructure.PlaceHolderService;
using LPS.Infrastructure.PlaceHolderService.Methods;
using LPS.Infrastructure.Skip;
using LPS.Infrastructure.VariableServices;
using LPS.Infrastructure.VariableServices.GlobalVariableManager;
using LPS.UI.Common.DTOs;
using LPS.UI.Common.Extensions;
using LPS.UI.Core.BuildServices;
using LPS.UI.Core.Web.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using DomainLogger = LPS.Domain.Common.Interfaces.ILogger;
using DomainRequest = LPS.Domain.HttpRequest;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceRequestService(
    IWorkspaceSettingsService settings,
    ILogger<WorkspaceRequestService> diagnostics,
    IWorkspacePreviewCookies? previewCookies = null) : IWorkspaceRequestService, IWorkspaceSequenceRequestService
{
    private const int MaximumBodyBytes = 1024 * 1024;
    private const string RequestTimedOut = "The API request timed out.";
    private Func<HttpClientConfiguration, CookieContainer?, X509Certificate2?, HttpClient> CreatePreviewClient { get; }
        = HttpClientTransportFactory.CreatePreview;

    internal WorkspaceRequestService(IWorkspaceSettingsService settings, ILogger<WorkspaceRequestService> diagnostics,
        IWorkspacePreviewCookies? previewCookies, Func<HttpClientConfiguration, CookieContainer?, X509Certificate2?, HttpClient> createPreviewClient)
        : this(settings, diagnostics, previewCookies)
        => CreatePreviewClient = createPreviewClient;

    public async Task<WorkspaceRequestResult> SendAsync(HttpRequestDto request, CancellationToken token, Guid? cookieSession = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Retry validation rules target the DTO itself (the empty property path).
        var validation = new LPSValidators.RequestValidator(request).Validate(request,
            options => options.IncludeProperties(nameof(HttpRequestDto.ThinkTime), string.Empty));
        if (!validation.IsValid)
            throw new ValidationException(validation.Errors);
        return (await SendRequestsAsync([request], null, [], token, cookieSession: cookieSession))[0];
    }

    public Task<IReadOnlyList<WorkspaceRequestResult>> SendAsync(HttpIterationDto iteration, CancellationToken token, Guid? cookieSession = null)
        => SendAsync(new WorkspaceRequestPreview(iteration), token, cookieSession);

    public Task<IReadOnlyList<WorkspaceRequestResult>> SendAsync(
        HttpIterationDto iteration, IReadOnlyList<VariableDto> variables, CancellationToken token)
        => SendAsync(new WorkspaceRequestPreview(iteration, variables), token);

    public Task<IReadOnlyList<WorkspaceRequestResult>> SendAsync(WorkspaceRequestPreview preview, CancellationToken token, Guid? cookieSession = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var iteration = preview.Iteration;
        ArgumentNullException.ThrowIfNull(iteration);
        var variablePlan = new PlanDto
        {
            Name = "Preview", Variables = preview.Variables?.ToList() ?? [],
            Environments = preview.Environments?.ToList() ?? []
        };
        new LPSValidators.PlanValidator(variablePlan).ValidateAndThrow(variablePlan);
        var environment = WorkspaceEnvironmentSelection.Select(variablePlan, preview.EnvironmentName);
        var definitions = variablePlan.Variables.Select((variable, index) => (variable, $"Variables[{index}]"));
        if (environment != null)
        {
            var environmentIndex = variablePlan.Environments.IndexOf(environment);
            definitions = definitions.Concat(environment.Variables.Select((variable, index) =>
                (variable, $"Environments[{environmentIndex}].Variables[{index}]")));
        }
        if (iteration.HttpRequests == null)
            throw new ArgumentException("Choose an ordered iteration to test a sequence.");
        var validation = new LPSValidators.IterationValidator(iteration).Validate();
        if (!validation.IsValid)
            throw new ValidationException(validation.Errors);
        return SendRequestsAsync(iteration.HttpRequests, iteration.BaseUrl, definitions, token, iteration, cookieSession);
    }

    private async Task<IReadOnlyList<WorkspaceRequestResult>> SendRequestsAsync(
        IReadOnlyList<HttpRequestDto> requests, string? baseUrl,
        IEnumerable<(VariableDto Variable, string Path)> definitions, CancellationToken token,
        HttpIterationDto? iteration = null, Guid? cookieSession = null)
    {
        var logger = new PreviewLogger(diagnostics);
        var config = HostingExtensions.ResolveHttpClientConfiguration((await settings.GetAsync(token)).Settings.HttpClient, logger);
        var jar = cookieSession is Guid session
            ? (previewCookies ?? throw new InvalidOperationException("Workspace preview cookies are not configured.")).GetOrCreate(session)
            : null;
        using var client = CreatePreviewClient(config, jar, null);
        var operation = new RuntimeOperationIdProvider();
        var sessions = new SessionManager(operation, logger);
        var variables = new VariableManager(operation, logger);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var bodies = new MemoryCacheService<string>(memory);
        var services = new ServiceCollection();
        services.AddSingleton<DomainLogger>(logger);
        services.AddSingleton<IRuntimeOperationIdProvider>(operation);
        services.AddSingleton<ISessionManager>(sessions);
        services.AddSingleton<IVariableManager>(variables);
        services.AddSingleton<ICacheService<string>>(bodies);
        services.AddSingleton<INodeMetadata>(_ => new NodeMetadata(ClusterConfiguration.GetDefaultInstance(INode.NodeIP, 0)));
        services.AddSingleton<IExpressionEvaluator, ExpressionEvaluator>();
        services.AddPlaceholderResolution();
        services.AddSingleton<PreviewPlaceholderProcessor>(provider => new PreviewPlaceholderProcessor(
            new PlaceholderProcessor(provider.GetServices<IPlaceholderMethod>(), sessions, variables, operation, logger), token));
        services.AddSingleton<IPlaceholderProcessor>(provider => provider.GetRequiredService<PreviewPlaceholderProcessor>());
        using var provider = services.BuildServiceProvider();
        var processor = provider.GetRequiredService<PreviewPlaceholderProcessor>();
        var resolver = provider.GetRequiredService<IPlaceholderResolverService>();
        var evaluator = provider.GetRequiredService<IExpressionEvaluator>();
        var executor = new DomainRequest.Executor(evaluator, logger, operation);
        var factory = new VariableFactory(resolver, logger, operation);
        foreach (var (definition, path) in definitions)
        {
            try
            {
                var holder = await VariableBuilder.CreateAsync(factory, definition, token);
                await variables.PutAsync(definition.Name, holder, token);
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidCastException or OverflowException)
            {
                throw new ValidationException([new ValidationFailure($"{path}.Value",
                    $"Variable '{definition.Name}' could not be resolved as {definition.As}. Check its value and any referenced variables or methods.")]);
            }
        }
        var messages = new MessageService(new HttpHeadersService(config, resolver), logger, operation,
            new MemoryCacheService<long>(memory), resolver);
        var sanitization = new UrlSanitizationService();
        var responses = new ResponseProcessingService(bodies, logger, operation,
            new ResponsePersistenceFactory(operation, logger, bodies, sanitization), null, sanitization, null);
        IHttpPreviewClientService engine = new HttpPreviewClientService(config, logger, operation, bodies,
            new MemoryCacheService<IHttpResponseVariableHolder>(memory), sessions, messages,
            responses, variables, resolver, client);
        var mapper = new MapperConfiguration(configuration =>
            configuration.AddProfile(new DtoToCommandProfile(resolver, engine.SessionId)),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance).CreateMapper();
        var results = new List<WorkspaceRequestResult>();
        WorkspaceRequestResult SkippedResult(string reason)
        {
            logger.Log(reason, LPSLoggingLevel.Information, token);
            return new(null, "", "", new Dictionary<string, string[]>(), "", "text", 0, false, 0,
                Skipped: true, SkipReason: reason, ResolvedVariables: []);
        }
        try
        {
            if (iteration != null)
            {
                await evaluator.RunExpressionsAsync(iteration.Before, engine.SessionId, token);

                if (await evaluator.EvaluateAsync(iteration.SkipIf, engine.SessionId, token))
                {
                    token.ThrowIfCancellationRequested();
                    var skipped = SkippedResult($"Sequence skipped because iteration skipIf '{iteration.SkipIf}' evaluated to true. No requests were sent.");
                    return Enumerable.Repeat(skipped, requests.Count).ToArray();
                }
            }
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var draft in requests)
                {
                    token.ThrowIfCancellationRequested();
                    processor.BeginRequest();
                    draft.DeepCopy(out var copy);
                    var sequenceUrl = baseUrl == null && RequestSequenceUrl.IsAbsolute(copy.URL)
                        ? null : new RequestSequenceUrl(baseUrl, copy.URL);
                    copy.URL = sequenceUrl?.Url ?? copy.URL;
                    copy.HttpMethod = await resolver.ResolvePlaceholdersAsync<string>(copy.HttpMethod, engine.SessionId, token);
                    copy.HttpVersion = await resolver.ResolvePlaceholdersAsync<string>(copy.HttpVersion, engine.SessionId, token);
                    if (string.IsNullOrWhiteSpace(copy.HttpMethod))
                        throw new ArgumentException("Choose a supported HTTP method.");
                    if (!MessageService.SupportsContent(copy.HttpMethod)) copy.Payload = null;
                    // Preview sends the chosen page, not its embedded resources or saved-response files.
                    copy.SaveResponse = "false";
                    copy.DownloadHtmlEmbeddedResources = "false";
                    var request = BuildRequest(copy, sequenceUrl, mapper, logger, operation);
                    ValidatePreviewRequest(request);
                    HttpResponsePreview? preview = null;
                    double elapsed = 0;
                    var sendAttempt = async (int attempt, CancellationToken cancellation) =>
                    {
                        using var certificate = LoadCertificate(request);
                        using var certificateClient = certificate == null ? null
                            : CreatePreviewClient(config, jar, certificate);
                        var started = Stopwatch.GetTimestamp();
                        try
                        {
                            preview = await engine.SendAsync(request, MaximumBodyBytes, cancellation, certificateClient, attempt);
                        }
                        catch (Exception exception) when (exception is NotSupportedException or ArgumentException)
                        {
                            var page = results.Count + 1;
                            var name = string.IsNullOrWhiteSpace(draft.Name) ? $"page {page}" : $"'{draft.Name}' (page {page})";
                            var message = $"Request {name} could not be sent. {exception.Message}";
                            if (results.Count > 0)
                            {
                                var previous = results[^1];
                                var previousName = requests[results.Count - 1].Name;
                                var previousLabel = string.IsNullOrWhiteSpace(previousName) ? $"page {results.Count}" : $"'{previousName}'";
                                message += previous switch
                                {
                                    { Skipped: true } => $" The preceding request {previousLabel} was skipped.",
                                    { Error: not null } => $" The preceding request {previousLabel} failed.",
                                    _ => $" The preceding request {previousLabel} returned HTTP {previous.StatusCode}" +
                                        (previous.BodyBytes == 0 ? " with an empty response body." : ".")
                                };
                            }
                            throw new ArgumentException(message, exception);
                        }
                        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                        {
                            throw new TimeoutException(RequestTimedOut);
                        }
                        elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        return preview.Response;
                    };
                    CommandExecutionStatus status;
                    try
                    {
                        status = await executor.ExecuteAsync(request, engine.SessionId, sendAttempt, token);
                    }
                    catch (Exception exception) when (requests.Count > 1 &&
                        exception is HttpRequestException or HttpIOException or TimeoutException)
                    {
                        token.ThrowIfCancellationRequested();
                        var error = exception is TimeoutException ? RequestTimedOut
                            : "The target API could not be reached or returned an invalid response.";
                        diagnostics.LogWarning(exception, "Sequence preview request on page {PageNumber} failed.", results.Count + 1);
                        results.Add(processor.CompleteRequest(new(null, "", "", new Dictionary<string, string[]>(),
                            "", "text", 0, false, 0, Error: error)));
                        continue;
                    }
                    if (status == CommandExecutionStatus.Skipped)
                    {
                        results.Add(processor.CompleteRequest(SkippedResult(
                            $"Request skipped because skipIf '{request.SkipIf}' evaluated to true. No request was sent.")));
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    if (preview == null)
                        throw new InvalidOperationException("The executed request did not produce a preview response.");
                    results.Add(processor.CompleteRequest(await FormatPreviewAsync(preview, elapsed, token)));
                }
            }
            finally
            {
                if (iteration != null && !token.IsCancellationRequested)
                    await evaluator.RunExpressionsAsync(iteration.After, engine.SessionId, token);
            }
            token.ThrowIfCancellationRequested();
            return results;
        }
        finally
        {
            processor.Clear();
            sessions.CleanupSession(engine.SessionId);
        }
    }

    private static DomainRequest BuildRequest(HttpRequestDto copy, RequestSequenceUrl? sequenceUrl,
        IMapper mapper, DomainLogger logger, IRuntimeOperationIdProvider operation)
    {
        try
        {
            var command = mapper.Map<DomainRequest.SetupCommand>(copy, options =>
            {
                if (sequenceUrl != null) options.Items[nameof(DomainRequest.SetupCommand.SequenceUrl)] = sequenceUrl;
            });
            command.SequenceUrl = sequenceUrl;
            var request = new DomainRequest(command, logger, operation);
            if (!request.IsValid)
                throw new ArgumentException(string.Join(" ", command.ValidationErrors.Values.SelectMany(errors => errors)));
            if (copy.Capture != null)
            {
                var captureCommand = mapper.Map<CaptureHandler.SetupCommand>(copy.Capture);
                var capture = new CaptureHandler(captureCommand, logger, operation);
                if (!capture.IsValid)
                    throw new ArgumentException(string.Join(" ", captureCommand.ValidationErrors.Values.SelectMany(errors => errors)));
                request.SetCapture(capture);
            }
            return request;
        }
        catch (AutoMapperMappingException exception)
        {
            var cause = exception.GetBaseException();
            if (cause is OperationCanceledException)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cause).Throw();
            throw new ArgumentException(cause.Message, exception);
        }
    }

    private static void ValidatePreviewRequest(DomainRequest request)
    {
        if (!Uri.TryCreate(request.Url.Url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            throw new ArgumentException("Enter an absolute HTTP or HTTPS request URL.");
        if (request.HttpMethod?.ToUpperInvariant() is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS"))
            throw new ArgumentException("Choose a supported HTTP method.");
        if (request.HttpVersion is not ("1.1" or "2.0"))
            throw new ArgumentException("Choose HTTP 1.1 or 2.0.");
        if (!string.IsNullOrWhiteSpace(request.ClientCertificatePath) && uri.Scheme != "https")
            throw new ArgumentException("Client certificate authentication requires an HTTPS request URL.");
    }

    private static async Task<WorkspaceRequestResult> FormatPreviewAsync(HttpResponsePreview preview, double elapsed, CancellationToken token)
    {
        var responseBody = await FormatBodyAsync(preview.Body, preview.Headers, token);
        WorkspaceSentRequest? sent = null;
        if (preview.Request is { } request)
        {
            var requestBody = await FormatBodyAsync(request.Body, request.Headers, token);
            sent = new(request.Method, request.Url, request.HttpVersion.ToString(), request.Headers,
                requestBody.Body, requestBody.Encoding, request.Body.Length, request.Truncated,
                request.TotalBodyBytes, requestBody.Base64);
        }
        return new((int)preview.Response.StatusCode, preview.Response.StatusMessage ?? "", preview.HttpVersion.ToString(),
            preview.Headers, responseBody.Body, responseBody.Encoding, preview.Body.Length, preview.Truncated, elapsed,
            responseBody.Base64, sent);
    }

    private static async Task<(string Body, string Encoding, string? Base64)> FormatBodyAsync(
        byte[] bytes, IReadOnlyDictionary<string, string[]> headers, CancellationToken token)
    {
        using var content = new ByteArrayContent(bytes);
        if (headers.TryGetValue("Content-Type", out var types))
            content.Headers.TryAddWithoutValidation("Content-Type", types);
        var mediaType = content.Headers.ContentType?.MediaType;
        var text = mediaType == null || mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || mediaType is "application/javascript" or "application/x-www-form-urlencoded";
        var body = text ? await content.ReadAsStringAsync(token) : Convert.ToBase64String(bytes);
        return (body, text ? "text" : "base64", text ? Convert.ToBase64String(bytes) : null);
    }

    private static X509Certificate2? LoadCertificate(DomainRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ClientCertificatePath)) return null;
        X509Certificate2 certificate;
        try
        {
            certificate = ClientCertificateLoader.Load(request.ClientCertificatePath, request.ClientCertificatePassword);
        }
        catch (CryptographicException exception)
        {
            throw new ArgumentException("The client certificate could not be opened. Check the file and its password.", exception);
        }
        catch (IOException exception)
        {
            throw new ArgumentException("The client certificate file could not be read. Choose the file again.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new ArgumentException("The client certificate file could not be read. Check its access permissions.", exception);
        }
        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new ArgumentException("The client certificate has no private key. Choose a PFX or P12 containing its private key.");
        }
        return certificate;
    }

    private sealed class PreviewPlaceholderProcessor(
        PlaceholderProcessor inner, CancellationToken operationToken) : IPlaceholderProcessor
    {
        private const int MaximumEntries = 200;
        private const int MaximumFieldCharacters = 4096;
        private const int MaximumTotalCharacters = 65536;
        private readonly object _gate = new();
        private List<WorkspaceResolvedVariable>? _resolutions;
        private int _characters;
        private bool _truncated;

        public void BeginRequest()
        {
            lock (_gate)
            {
                Reset();
                _resolutions = [];
            }
        }

        public WorkspaceRequestResult CompleteRequest(WorkspaceRequestResult result)
        {
            lock (_gate)
            {
                var snapshot = result with
                {
                    ResolvedVariables = _resolutions?.ToArray() ?? [],
                    ResolvedVariablesTruncated = _truncated
                };
                Reset();
                return snapshot;
            }
        }

        public void Clear()
        {
            lock (_gate) Reset();
        }

        private void Reset()
        {
            _resolutions = null;
            _characters = 0;
            _truncated = false;
        }

        public async Task<string> ProcessPlaceholderAsync(string placeholder, string sessionId, CancellationToken token)
        {
            token = token.CanBeCanceled ? token : operationToken;
            token.ThrowIfCancellationRequested();
            var resolved = await inner.ProcessPlaceholderAsync(placeholder, sessionId, token);
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_resolutions != null)
                {
                    var remaining = MaximumTotalCharacters - _characters;
                    if (_resolutions.Count >= MaximumEntries || remaining < 3)
                    {
                        _truncated = true;
                    }
                    else
                    {
                        var name = Limit(placeholder, Math.Min(MaximumFieldCharacters - 3, remaining - 3));
                        var expression = "${" + name + "}";
                        var value = Limit(resolved, Math.Min(MaximumFieldCharacters, remaining - expression.Length));
                        var truncated = name.Length != placeholder.Length || value.Length != resolved.Length;
                        _resolutions.Add(new(expression, value, truncated));
                        _characters += expression.Length + value.Length;
                        _truncated |= truncated;
                    }
                }
            }
            return resolved;
        }

        private static string Limit(string text, int maximum)
        {
            if (text.Length <= maximum) return text;
            var length = maximum;
            if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
            return text[..length];
        }
    }

    private sealed class PreviewLogger(Microsoft.Extensions.Logging.ILogger diagnostics) : DomainLogger
    {
        public bool IsEnabled(LPSLoggingLevel level) => diagnostics.IsEnabled(ToLogLevel(level));

        public void Log(string eventId, string message, LPSLoggingLevel level, CancellationToken token = default)
            => Log(message, level, token);
        public void Log(string message, LPSLoggingLevel level, CancellationToken token = default)
            => diagnostics.Log(ToLogLevel(level), "{Message}", message);

        private static LogLevel ToLogLevel(LPSLoggingLevel level)
            => level switch
            {
                LPSLoggingLevel.Verbose => LogLevel.Debug,
                LPSLoggingLevel.Information => LogLevel.Information,
                LPSLoggingLevel.Warning => LogLevel.Warning,
                LPSLoggingLevel.Error => LogLevel.Error,
                _ => LogLevel.Critical
            };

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
