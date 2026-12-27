using AutoMapper;
using LPS.Domain;
using LPS.Domain.Common;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.LPSFlow.LPSHandlers;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Domain.LPSSession;
using LPS.UI.Common.DTOs;
using LPS.UI.Common;
using LPS.Infrastructure.Common;
using LPS.UI.Core.Build.Services;
using System.Net;
using System.Linq;
using System.Globalization;


namespace LPS.AutoMapper
{

    public class DtoToCommandProfile : Profile
    {
        private readonly IPlaceholderResolverService _placeholderResolver;
        private readonly string _sessionId;

        public DtoToCommandProfile(IPlaceholderResolverService placeholderResolver, string sessionId)
        {
            _placeholderResolver = placeholderResolver ?? throw new ArgumentNullException(nameof(placeholderResolver));
            _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));

            ConfigureMappings();
        }

        private void ConfigureMappings()
        {
            // Map PlanDto to Plan.SetupCommand
            CreateMap<PlanDto, Plan.SetupCommand>()
            .ForMember(dest => dest.Name, opt => opt.MapFrom(src => ResolvePlaceholderAsync<string>(src.Name).Result))
            .ForMember(dest => dest.Id, opt => opt.Ignore()) // Ignore unmapped properties
            .ForMember(dest => dest.IsValid, opt => opt.Ignore())
            .ForMember(dest => dest.ValidationErrors, opt => opt.Ignore());

            // Map RoundDto to Round.SetupCommand
            CreateMap<RoundDto, Round.SetupCommand>()
                .ForMember(dest => dest.Name, opt => opt.MapFrom(src => ResolvePlaceholderAsync<string>(src.Name).Result))
                .ForMember(dest => dest.StartupDelay, opt => opt.MapFrom(src => ResolvePlaceholderAsync<int>(src.StartupDelay).Result))
                .ForMember(dest => dest.NumberOfClients, opt => opt.MapFrom(src => ResolvePlaceholderAsync<int?>(src.NumberOfClients).Result))
                .ForMember(dest => dest.ArrivalDelay, opt => opt.MapFrom(src => ResolveArrivalDelay(src)))
                .ForMember(dest => dest.DelayClientCreationUntilIsNeeded, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(src.DelayClientCreationUntilIsNeeded).Result))
                .ForMember(dest => dest.RunInParallel, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(src.RunInParallel).Result))
                .ForMember(dest => dest.RunClientsSequentially, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(src.RunClientsSequentially).Result))
                .ForMember(dest => dest.Tags, opt => opt.MapFrom(src => src.Tags.Select(tag => ResolvePlaceholderAsync<string>(tag).Result).ToList()))
                .ForMember(dest => dest.Stages, opt => opt.Ignore())
                .ForMember(dest => dest.Id, opt => opt.Ignore()) // Ignore unmapped properties
                .ForMember(dest => dest.IsValid, opt => opt.Ignore())
                .ForMember(dest => dest.ValidationErrors, opt => opt.Ignore())
                .AfterMap((RoundDto src, Round.SetupCommand dest) =>
                {
                    if (src.Stages is not null && src.Stages.Count > 0)
                    {
                        dest.Stages = src.Stages.Select(s => new Stage(
                            ResolvePlaceholderAsync<int>(s.NumberOfClients).Result,
                            ResolveArrivalDelay(s.RampDuration, s.ArrivalDelay, s.NumberOfClients, src.RunClientsSequentially),
                            ResolvePlaceholderAsync<int>(s.StartupDelay).Result
                        )).ToList();
                    }
                });

            // Map HttpIterationDto to HttpIteration.SetupCommand
            CreateMap<HttpIterationDto, HttpIteration.SetupCommand>()
                .ForMember(dest => dest.Name, opt => opt.MapFrom(src => ResolvePlaceholderAsync<string>(src.Name).Result))
                .ForMember(dest => dest.StartupDelay, opt => opt.MapFrom(src => ResolvePlaceholderAsync<int>(src.StartupDelay).Result))
                .ForMember(dest => dest.MaximizeThroughput, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(src.MaximizeThroughput).Result))
                .ForMember(dest => dest.Mode, opt => opt.MapFrom(src => ResolvePlaceholderAsync<IterationMode?>(src.Mode).Result))
                .ForMember(dest => dest.RequestCount, opt => opt.MapFrom(src => ResolvePlaceholderAsync<int?>(src.RequestCount).Result))
                .ForMember(dest => dest.Duration, opt => opt.MapFrom(src => ResolvePlaceholderAsync<int?>(src.Duration).Result))
                .ForMember(dest => dest.BatchSize, opt => opt.MapFrom(src => ResolvePlaceholderAsync<int?>(src.BatchSize).Result))
                .ForMember(dest => dest.CoolDownTime, opt => opt.MapFrom(src => ResolvePlaceholderAsync<int?>(src.CoolDownTime).Result))
                .ForMember(dest => dest.SkipIf, opt => opt.MapFrom(src => src.SkipIf))
                .ForMember(dest => dest.Before, opt => opt.MapFrom(src => src.Before))
                .ForMember(dest => dest.After, opt => opt.MapFrom(src => src.After))
                .ForMember(dest => dest.FailureRules, opt => opt.Ignore())     // we'll set it in AfterMap
                .ForMember(dest => dest.TerminationRules, opt => opt.Ignore()) // we'll set it in AfterMap
                .ForMember(dest => dest.Id, opt => opt.Ignore()) // Ignore unmapped properties
                .ForMember(dest => dest.IsValid, opt => opt.Ignore())
                .ForMember(dest => dest.ValidationErrors, opt => opt.Ignore())
                .AfterMap((HttpIterationDto src, HttpIteration.SetupCommand dest) =>
                {
                    // ----- FailureRules (Inline Operators) -----
                    if (src.FailureRules is not null && src.FailureRules.Count > 0)
                    {
                        dest.FailureRules = src.FailureRules.Select(fr =>
                        {
                            var resolvedMetric = ResolvePlaceholderAsync<string>(fr.Metric).Result;
                            var resolvedErrorStatusCodes = ResolvePlaceholderAsync<string>(fr.ErrorStatusCodes).Result;
                            var resolvedExpression = fr.Expression;
                            return new FailureRule(resolvedMetric, resolvedErrorStatusCodes, resolvedExpression);
                        }).ToList();
                    }
                    else
                    {
                        dest.FailureRules = new List<FailureRule>();
                    }

                    // ----- TerminationRules (Inline Operators) -----
                    if (src.TerminationRules is not null && src.TerminationRules.Count > 0)
                    {
                        dest.TerminationRules = src.TerminationRules.Select(tr =>
                        {
                            var resolvedMetric = ResolvePlaceholderAsync<string>(tr.Metric).Result;
                            var resolvedGracePeriod = string.IsNullOrWhiteSpace(tr.GracePeriod)
                                ? TimeSpan.Zero
                                : ResolvePlaceholderAsync<TimeSpan>(tr.GracePeriod).Result;
                            var resolvedErrorStatusCodes = ResolvePlaceholderAsync<string>(tr.ErrorStatusCodes).Result;
                            var resolvedExpression = tr.Expression;
                            return new TerminationRule(resolvedMetric, resolvedGracePeriod, resolvedErrorStatusCodes, resolvedExpression);
                        }).ToList();
                    }
                    else
                    {
                        dest.TerminationRules = new List<TerminationRule>();
                    }
                });

            // Map HttpRequestDto to HttpRequest.SetupCommand
            // Resolve URL scheme/hostname during mapping, leaving path/query bindings for send time.
            CreateMap<HttpRequestDto, HttpRequest.SetupCommand>()
                .ForMember(dest => dest.Url, opt => opt.MapFrom((src, dest, member, context) =>
                    context.TryGetItems(out var items) && items.TryGetValue(nameof(HttpRequest.SetupCommand.SequenceUrl), out var value) &&
                    value is LPS.Domain.LPSRequest.LPSHttpRequest.RequestSequenceUrl sequenceUrl
                        ? ResolveUrlSchemeAndHostName(new URL(sequenceUrl.Url))
                        : ResolveUrlSchemeAndHostName(new URL(src.URL))))
                .ForMember(dest => dest.SequenceUrl, opt => opt.Ignore())
                .ForMember(dest => dest.HttpMethod, opt => opt.MapFrom(src => src.HttpMethod))
                .ForMember(dest => dest.HttpVersion, opt => opt.MapFrom(src => src.HttpVersion))
                .ForMember(dest => dest.SkipIf, opt => opt.MapFrom(src => src.SkipIf))
                .ForMember(dest => dest.Before, opt => opt.MapFrom(src => src.Before))
                .ForMember(dest => dest.After, opt => opt.MapFrom(src => src.After))
                .ForMember(dest => dest.Retry, opt => opt.MapFrom(src => BuildRetryPolicy(src)))
                .ForMember(dest => dest.ThinkTime, opt => opt.MapFrom(src => ResolvePlaceholderAsync<int>(
                    string.IsNullOrWhiteSpace(src.ThinkTime) ? "0" : src.ThinkTime).Result))
                .ForMember(dest => dest.HttpHeaders, opt => opt.MapFrom(src => src.HttpHeaders.ToDictionary(
                    kvp => kvp.Key,
                    kvp => kvp.Value)))
                .ForMember(dest => dest.Payload, opt => opt.MapFrom(src => MapPayload(src.Payload)))
                .ForMember(dest => dest.DownloadHtmlEmbeddedResources, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(src.DownloadHtmlEmbeddedResources).Result))
                .ForMember(dest => dest.SaveResponse, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(src.SaveResponse).Result))
                .ForMember(dest => dest.CaptureEveryResponse, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(
                    string.IsNullOrWhiteSpace(src.CaptureEveryResponse) ? "true" : src.CaptureEveryResponse).Result))
                .ForMember(dest => dest.SupportH2C, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(src.SupportH2C).Result))
                .ForMember(dest => dest.ClientCertificatePath, opt => opt.MapFrom(src => ResolvePlaceholderAsync<string>(src.ClientCertificatePath ?? string.Empty).Result))
                .ForMember(dest => dest.ClientCertificatePassword, opt => opt.MapFrom(src => ResolvePlaceholderAsync<string>(src.ClientCertificatePassword ?? string.Empty).Result))
                .ForMember(dest => dest.Id, opt => opt.Ignore()) // Ignore unmapped properties
                .ForMember(dest => dest.IsValid, opt => opt.Ignore())
                .ForMember(dest => dest.ValidationErrors, opt => opt.Ignore());

            // Map CaptureHandlerDto to CaptureHandler.SetupCommand
            CreateMap<CaptureHandlerDto, CaptureHandler.SetupCommand>()
                .ForMember(dest => dest.To, opt => opt.MapFrom(src => ResolvePlaceholderAsync<string>(src.To).Result))
                .ForMember(dest => dest.As, opt => opt.MapFrom(src => ResolvePlaceholderAsync<string>(src.As).Result))
                .ForMember(dest => dest.MakeGlobal, opt => opt.MapFrom(src => ResolvePlaceholderAsync<bool>(src.MakeGlobal).Result))
                .ForMember(dest => dest.Regex, opt => opt.MapFrom(src => ResolvePlaceholderAsync<string>(src.Regex).Result))
                .ForMember(dest => dest.Id, opt => opt.Ignore()) // Ignore unmapped properties
                .ForMember(dest => dest.IsValid, opt => opt.Ignore())
            .ForMember(dest => dest.ValidationErrors, opt => opt.Ignore());
        }

        private int ResolveArrivalDelay(RoundDto src)
        {
            if (!string.IsNullOrWhiteSpace(src.RampDuration) && src.Stages?.Count > 0)
                throw new ArgumentException("Specify RampDuration on each stage instead of the round when using stages.");
            return ResolveArrivalDelay(src.RampDuration, src.ArrivalDelay, src.NumberOfClients, src.RunClientsSequentially);
        }

        private int ResolveArrivalDelay(string? rampDuration, string? arrivalDelay, string numberOfClients, string runClientsSequentially)
        {
            if (string.IsNullOrWhiteSpace(rampDuration))
                return ResolvePlaceholderAsync<int>(arrivalDelay ?? "0").Result;
            if (!string.IsNullOrWhiteSpace(arrivalDelay))
                throw new ArgumentException("Specify either RampDuration or ArrivalDelay, not both.");
            if (ResolvePlaceholderAsync<bool>(runClientsSequentially).Result)
                throw new ArgumentException("RampDuration requires concurrent clients.");

            var duration = ResolvePlaceholderAsync<string>(rampDuration).Result;
            if (!decimal.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                throw new ArgumentException("RampDuration must be a positive number of seconds.");
            return ArrivalTiming.CalculateArrivalDelay(seconds, ResolvePlaceholderAsync<int>(numberOfClients).Result);
        }

        private RetryPolicy? BuildRetryPolicy(HttpRequestDto src)
        {
            if (src?.Retry == null)
                return null;

            string? retryIf = src?.Retry?.If;
            string? stopIf = src?.Retry?.StopIf;
            string? maxRetries = src?.Retry?.MaxRetries;
            string? strategy = src?.Retry?.Strategy;
            string? delay = src?.Retry?.DelayInMs;
            string? maxDelay = src?.Retry?.MaxDelayInMs;

            bool hasMaxDelayInput = !string.IsNullOrWhiteSpace(maxDelay);
            bool hasDelayInput = !string.IsNullOrWhiteSpace(delay);

            var resolvedStrategy = ResolveRetryStrategy(strategy);
            return new RetryPolicy
            {
                If = retryIf ?? string.Empty,
                StopIf = stopIf ?? string.Empty,
                // DTO-level defaults and variable resolution for retry fields.
                MaxRetries = ResolvePlaceholderAsync<int?>(string.IsNullOrWhiteSpace(maxRetries) ? "1" : maxRetries).Result,
                Strategy = resolvedStrategy,
                DelayInMs = hasDelayInput
                    ? ResolvePlaceholderAsync<int?>(delay!).Result
                    : 100,
                MaxDelayInMs = hasMaxDelayInput
                    ? ResolvePlaceholderAsync<int?>(maxDelay!).Result
                    : (int?)null,
            };
        }

        private static RetryDelayStrategy ResolveRetryStrategy(string? strategy)
        {
            if (string.IsNullOrWhiteSpace(strategy))
                return RetryDelayStrategy.Fixed;

            return Enum.TryParse<RetryDelayStrategy>(strategy, ignoreCase: true, out var parsed)
                ? parsed
                : RetryDelayStrategy.Fixed;
        }

        private Payload MapPayload(PayloadDto payloadDto)
            => PayloadLoader.LoadAsync(payloadDto, CancellationToken.None,
                (value, token) => _placeholderResolver.ResolvePlaceholdersAsync<string>(value, _sessionId, token)).GetAwaiter().GetResult();
        private URL ResolveUrlSchemeAndHostName(URL url)
        {
            var prefix = url.BaseUrl;
            if (string.IsNullOrEmpty(url.HostName) || !url.Url.StartsWith(prefix, StringComparison.Ordinal))
                throw new ArgumentException("The URL must contain a valid host or a URL placeholder.");

            var scheme = ResolvePlaceholderAsync<string>(url.Schema).Result;
            var host = ResolvePlaceholderAsync<string>(url.HostName).Result;
            var separator = string.IsNullOrEmpty(url.Schema) ? string.Empty : "://";
            return new URL(string.Concat(scheme, separator, host, url.Url[prefix.Length..]));
        }
        private async Task<T> ResolvePlaceholderAsync<T>(string value)
        {
            return await _placeholderResolver.ResolvePlaceholdersAsync<T>(value, _sessionId, CancellationToken.None);
        }
    }
}
