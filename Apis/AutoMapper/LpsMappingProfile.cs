using LPS.Domain.LPSSession;
using LPS.Domain;
using LPS.UI.Common.DTOs;
using Spectre.Console;
using AutoMapper;
using Profile = AutoMapper.Profile;
using HttpRequest = LPS.Domain.HttpRequest;

namespace Apis.AutoMapper
{
    public class LpsMappingProfile : Profile
    {
        public LpsMappingProfile()
        {
            // Plan -> PlanDto
            CreateMap<Plan, PlanDto>()
                .ForMember(d => d.Name, m => m.MapFrom(s => s.Name))
                // You can materialize rounds/iters later or via AfterMap if lazy
                .ForMember(d => d.Rounds, m => m.Ignore())
                .ForMember(d => d.Variables, m => m.Ignore())
                .ForMember(d => d.Environments, m => m.Ignore())
                .ForMember(d => d.Iterations, m => m.Ignore());

            // Round -> RoundDto
            CreateMap<Round, RoundDto>()
                .ForMember(d => d.Name, m => m.MapFrom(s => s.Name))
                .ForMember(d => d.BaseUrl, m => m.Ignore())
                .ForMember(d => d.StartupDelay, m => m.MapFrom(s => s.StartupDelay.ToString()))
                .ForMember(d => d.NumberOfClients, m => m.MapFrom(s => s.NumberOfClients.ToString()))
                .ForMember(d => d.ArrivalDelay, m => m.MapFrom(s => s.ArrivalDelay.HasValue ? s.ArrivalDelay.Value.ToString() : null))
                .ForMember(d => d.RampDuration, m => m.Ignore())
                .ForMember(d => d.DelayClientCreationUntilIsNeeded, m => m.MapFrom(s => s.DelayClientCreationUntilIsNeeded.Value.ToString().ToLower()))
                .ForMember(d => d.RunInParallel, m => m.MapFrom(s => s.RunInParallel.Value.ToString().ToLower()))
                .ForMember(d => d.RunClientsSequentially, m => m.MapFrom(s => s.RunClientsSequentially.Value.ToString().ToLower()))
                .ForMember(d => d.Tags, m => m.Ignore())
                .ForMember(d => d.Stages, m => m.MapFrom(s => s.Stages != null
                    ? s.Stages.Select(st => new StageDto
                    {
                        NumberOfClients = st.NumberOfClients.ToString(),
                        ArrivalDelay = st.ArrivalDelay.ToString(),
                        StartupDelay = st.StartupDelay.ToString()
                    }).ToList()
                    : null))
                .ForMember(d => d.Iterations, m => m.Ignore())
                .ForMember(d => d.ReferencedIterations, m => m.Ignore());

            // Iteration -> HttpIterationDto (only for HttpIteration)
            CreateMap<HttpIteration, HttpIterationDto>()
                .ForMember(d => d.Name, m => m.MapFrom(s => s.Name))
                .ForMember(d => d.StartupDelay, m => m.MapFrom(s => s.StartupDelay.ToString()))
                .ForMember(d => d.MaximizeThroughput, m => m.MapFrom(s => s.MaximizeThroughput.ToString().ToLower()))
                .ForMember(d => d.Mode, m => m.MapFrom(s => s.Mode.HasValue ? s.Mode.Value.ToString() : "R"))
                .ForMember(d => d.RequestCount, m => m.MapFrom(s => s.RequestCount.HasValue ? s.RequestCount.Value.ToString() : null))
                .ForMember(d => d.Duration, m => m.MapFrom(s => s.Duration.HasValue ? s.Duration.Value.ToString() : null))
                .ForMember(d => d.BatchSize, m => m.MapFrom(s => s.BatchSize.HasValue ? s.BatchSize.Value.ToString() : null))
                .ForMember(d => d.CoolDownTime, m => m.MapFrom(s => s.CoolDownTime.HasValue ? s.CoolDownTime.Value.ToString() : null))
                .ForMember(d => d.SkipIf, m => m.MapFrom(s => s.SkipIf))
                .ForMember(d => d.TerminationRules, m => m.MapFrom(s => s.TerminationRules != null
                    ? s.TerminationRules.Select(tr => new TerminationRuleDto
                    {
                        Metric = tr.Metric,
                        GracePeriod = tr.GracePeriod.ToString(),
                        ErrorStatusCodes = tr.ErrorStatusCodes
                    }).ToList()
                    : new List<TerminationRuleDto>()))
                .ForMember(d => d.FailureRules, m => m.MapFrom(s => s.FailureRules != null
                    ? s.FailureRules.Select(fr => new FailureRuleDto { Metric = fr.Metric, ErrorStatusCodes = fr.ErrorStatusCodes }).ToList()
                    : new List<FailureRuleDto>()))
                .ForMember(d => d.BaseUrl, m => m.MapFrom(s => s.BaseUrl))
                .ForMember(d => d.Requests, m => m.Ignore())
                .ForMember(d => d.HttpRequests, m => m.MapFrom(s => s.IsRequestSequence ? s.HttpRequests : null))
                .ForMember(d => d.HttpRequest, m => m.MapFrom(s => s.IsRequestSequence ? null : s.HttpRequest));

            // HttpRequest -> HttpRequestDto
            CreateMap<HttpRequest, HttpRequestDto>()
                .ForMember(d => d.URL, m => m.MapFrom(s => s.SequenceUrl != null ? s.SequenceUrl.Path : s.Url.Url))
                .ForMember(d => d.HttpMethod, m => m.MapFrom(s => s.HttpMethod))
                .ForMember(d => d.SkipIf, m => m.MapFrom(s => s.SkipIf))
                .ForMember(d => d.HttpVersion, m => m.MapFrom(s => s.HttpVersion))
                .ForMember(d => d.ThinkTime, m => m.MapFrom(s => s.ThinkTime.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                .ForMember(d => d.HttpHeaders, m => m.MapFrom(s => s.HttpHeaders))
                .ForMember(d => d.DownloadHtmlEmbeddedResources, m => m.MapFrom(s => s.DownloadHtmlEmbeddedResources.ToString().ToLower()))
                .ForMember(d => d.SaveResponse, m => m.MapFrom(s => s.SaveResponse.ToString().ToLower()))
                .ForMember(d => d.CaptureEveryResponse, m => m.MapFrom(s => s.CaptureEveryResponse.ToString().ToLowerInvariant()))
                .ForMember(d => d.SupportH2C, m => m.MapFrom(s => s.SupportH2C.ToString().ToLower()))
                .ForMember(d => d.ClientCertificatePath, m => m.MapFrom(s => s.ClientCertificatePath))
                .ForMember(d => d.ClientCertificatePassword, m => m.MapFrom(s => s.ClientCertificatePassword))
                .ForMember(d => d.Capture, m => m.MapFrom(s => s.Capture))
                .ForMember(d => d.Payload, option => option.Ignore())
;

            CreateMap<RetryPolicy, HttpRequestDto.RetryDto>()
                .ForMember(d => d.If, m => m.MapFrom(s => s.If))
                .ForMember(d => d.StopIf, m => m.MapFrom(s => s.StopIf))
                .ForMember(d => d.MaxRetries, m => m.MapFrom(s => s.MaxRetries.HasValue ? s.MaxRetries.Value.ToString() : null))
                .ForMember(d => d.Strategy, m => m.MapFrom(s => s.Strategy.ToString()))
                .ForMember(d => d.DelayInMs, m => m.MapFrom(s => s.DelayInMs.HasValue ? s.DelayInMs.Value.ToString() : null))
                .ForMember(d => d.MaxDelayInMs, m => m.MapFrom(s => s.MaxDelayInMs.HasValue ? s.MaxDelayInMs.Value.ToString() : null));

            // CaptureHandler -> CaptureHandlerDto
            CreateMap<LPS.Domain.LPSFlow.LPSHandlers.CaptureHandler, CaptureHandlerDto>()
                .ForMember(d => d.To, m => m.MapFrom(s => s.To))
                .ForMember(d => d.As, m => m.MapFrom(s => s.As))
                .ForMember(d => d.MakeGlobal, m => m.MapFrom(s => s.MakeGlobal.HasValue ? s.MakeGlobal.Value.ToString().ToLower() : "false"))
                .ForMember(d => d.Regex, m => m.MapFrom(s => s.Regex));

        }
    }

}





