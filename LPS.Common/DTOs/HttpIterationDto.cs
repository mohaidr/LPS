using LPS.Domain;
using LPS.Infrastructure.Common.LPSSerializer;
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using YamlDotNet.Serialization;

namespace LPS.UI.Common.DTOs
{
    public class HttpIterationDto : DtoBase<HttpIterationDto>
    {
        public HttpIterationDto()
        {
            Name = string.Empty;
            HttpRequest = new HttpRequestDto();
            TerminationRules = [];
            FailureRules = [];
            Before = [];
            After = [];
        }

        // Name of the iteration
        public string Name { get; set; }

        // Startup delay (can be a variable)
        [YamlAlias("delay")]
        [YamlMember(Alias = "delay")]
        public string StartupDelay { get; set; }

        // HTTP request details
        public HttpRequestDto? HttpRequest { get; set; }

        public string? BaseUrl { get; set; }

        public List<HttpRequestDto>? HttpRequests { get; set; }

        [JsonIgnore]
        [YamlIgnore]
        public IEnumerable<HttpRequestDto> Requests => HttpRequests != null ? HttpRequests : (HttpRequest == null ? [] : new[] { HttpRequest });

        // Maximize throughput (can be a variable)
        public string MaximizeThroughput { get; set; }

        // Iteration mode (can be a variable)
        private string _mode;
        public string Mode
        {
            get => string.IsNullOrWhiteSpace(_mode) ? "R" : _mode;
            set => _mode = value;
        }

        // Request count (can be a variable)
        private string _requestCount;
        public string RequestCount
        {
            get => ((string.IsNullOrWhiteSpace(_mode) || (_mode?.Equals("R", StringComparison.OrdinalIgnoreCase) ?? false)) && string.IsNullOrWhiteSpace(_requestCount)) ? "1" : _requestCount;
            set => _requestCount = value;
        }

        // Duration (can be a variable)
        public string Duration { get; set; }

        // Batch size (can be a variable)
        public string BatchSize { get; set; }

        // Cooldown time (can be a variable)
        public string CoolDownTime { get; set; }

        // Evaluator condition (can be a variable)
        public string SkipIf { get; set; }

        // Expressions run (for side-effects, e.g. $find) before this iteration's SkipIf.
        public List<string> Before { get; set; }

        // Expressions run (for side-effects, e.g. $find) after this iteration executes.
        public List<string> After { get; set; }

        // Inline operator support for failure rules
        public List<FailureRuleDto> FailureRules { get; set; }
        
        // Inline operator support for termination rules
        public List<TerminationRuleDto> TerminationRules { get; set; }

        // Deep copy method to create a new instance with the same data
        public void DeepCopy(out HttpIterationDto targetDto)
        {
            targetDto = new HttpIterationDto
            {
                Name = this.Name,
                BaseUrl = this.BaseUrl,
                StartupDelay = this.StartupDelay,
                MaximizeThroughput = this.MaximizeThroughput,
                Mode = this.Mode,
                RequestCount = this.RequestCount,
                Duration = this.Duration,
                BatchSize = this.BatchSize,
                CoolDownTime = this.CoolDownTime,
                SkipIf = this.SkipIf,
                Before = this.Before is null ? [] : [.. this.Before],
                After = this.After is null ? [] : [.. this.After],
                TerminationRules = [.. this.TerminationRules],
                FailureRules = [.. this.FailureRules]
            };

            // Deep copy HttpRequest
            if (HttpRequest != null)
            {
                HttpRequest.DeepCopy(out HttpRequestDto copiedHttpRequest);
                targetDto.HttpRequest = copiedHttpRequest;
            }
            else
                targetDto.HttpRequest = null;
            if (HttpRequests != null)
                targetDto.HttpRequests = HttpRequests.ConvertAll(request =>
                {
                    request.DeepCopy(out HttpRequestDto copy);
                    return copy;
                });
        }
    }

    // Failure rule with inline operator
    /// <summary>
    /// DTO for failure rules using inline operator syntax.
    /// Example: { Metric: "ErrorRate > 0.05", ErrorStatusCodes: ">= 500", Expression: "${Metrics.Main.Load.Throughput.ErrorRate} > 0.10" }
    /// </summary>
    public struct FailureRuleDto
    {
        /// <summary>
        /// Metric expression with inline operator.
        /// Examples: "ErrorRate > 0.05", "StatusCode >= 500", "TotalTime.P95 between 100 and 500"
        /// </summary>
        public string Metric { get; set; }

        /// <summary>
        /// For ErrorRate metrics: defines which HTTP status codes count as errors.
        /// Uses the same operator syntax as StatusCode rules.
        /// Examples: ">= 500", ">= 400", "= 401", "between 400 and 599"
        /// If not specified for ErrorRate, defaults to ">= 400" (all client and server errors).
        /// Ignored for non-ErrorRate metrics.
        /// </summary>
        public string ErrorStatusCodes { get; set; }

        /// <summary>
        /// Optional Flee expression condition.
        /// If this expression evaluates to true, failure is triggered immediately (independent of Metric).
        /// Examples: "${Metrics.Main.Load.Throughput.ErrorRate} > 0.10"
        /// </summary>
        public string Expression { get; set; }

    }

    // Termination rule V2 with inline operator
    /// <summary>
    /// DTO for termination rules using inline operator syntax with grace period.
    /// Example: { Metric: "ErrorRate > 0.10", GracePeriod: "00:05:00", ErrorStatusCodes: ">= 500", Expression: "${Metrics.Main.Load.Throughput.ErrorRate} > 0.10" }
    /// </summary>
    public struct TerminationRuleDto
    {
        /// <summary>
        /// Metric expression with inline operator.
        /// Examples: "ErrorRate > 0.10", "TotalTime.P90 > 1000", "StatusCode >= 500"
        /// </summary>
        public string Metric { get; set; }

        /// <summary>
        /// Optional grace period duration. Format: "00:05:00" (TimeSpan string).
        /// If omitted or empty, defaults to "00:00:00" (immediate termination when rule condition is met).
        /// </summary>
        public string GracePeriod { get; set; }

        /// <summary>
        /// For ErrorRate metrics: defines which HTTP status codes count as errors.
        /// Uses the same operator syntax as StatusCode rules.
        /// Examples: ">= 500", ">= 400", "= 429", "between 500 and 599"
        /// If not specified for ErrorRate, defaults to ">= 400" (all client and server errors).
        /// Ignored for non-ErrorRate metrics.
        /// </summary>
        public string ErrorStatusCodes { get; set; }

        /// <summary>
        /// Optional Flee expression condition to terminate.
        /// If this expression evaluates to true, termination is triggered immediately (independent of Metric).
        /// Examples: "${Metrics.Main.Load.Throughput.ErrorRate} > 0.10"
        /// </summary>
        public string Expression { get; set; }

    }
}
