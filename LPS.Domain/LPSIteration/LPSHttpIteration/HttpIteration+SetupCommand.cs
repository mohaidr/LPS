using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Enums;
using LPS.Domain.Domain.Common.Exceptions;
using LPS.Domain.LPSFlow.LPSHandlers;
using YamlDotNet.Serialization;

namespace LPS.Domain
{

    public partial class HttpIteration
    {
        new public class SetupCommand : ICommand<HttpIteration>, IValidCommand<HttpIteration>
        {

            public SetupCommand()
            {
                MaximizeThroughput = false;
                TerminationRules = [];
                FailureRules = [];
                ValidationErrors = new Dictionary<string, List<string>>();
            }

            public void Execute(HttpIteration entity)
            {
                ArgumentNullException.ThrowIfNull(entity);
                entity?.Setup(this);
            }

            [JsonIgnore]
            [YamlIgnore]
            public Guid? Id { get; set; }
            public int StartupDelay { get; set; }
            public virtual string Name { get; set; }
            public bool? MaximizeThroughput { get; set; }
            public IterationMode? Mode { get; set; }
            public int? RequestCount { get; set; }
            public int? Duration { get; set; }
            public int? BatchSize { get; set; }
            public int? CoolDownTime { get; set; }
            public string SkipIf {  get; set; }

            public List<string> Before { get; set; }

            public List<string> After { get; set; }
            
            // Inline operator support for termination
            public ICollection<TerminationRule> TerminationRules { get; set; }
            
            // Inline operator support for failure rules
            public ICollection<FailureRule> FailureRules { get; set; }

            [JsonIgnore]
            [YamlIgnore]
            public bool IsValid { get; set; }

            [JsonIgnore]
            [YamlIgnore]
            public IDictionary<string, List<string>> ValidationErrors { get; set; }

            public void Copy(SetupCommand targetCommand)
            {
                targetCommand.Id = this.Id;
                targetCommand.Name = this.Name;
                targetCommand.StartupDelay = this.StartupDelay;
                targetCommand.MaximizeThroughput = this.MaximizeThroughput;
                targetCommand.Mode = this.Mode;
                targetCommand.RequestCount = this.RequestCount;
                targetCommand.Duration = this.Duration;
                targetCommand.BatchSize = this.BatchSize;
                targetCommand.CoolDownTime = this.CoolDownTime;
                targetCommand.IsValid = this.IsValid;
                targetCommand.TerminationRules = [.. this.TerminationRules];
                targetCommand.FailureRules = [.. this.FailureRules];
                targetCommand.SkipIf = this.SkipIf;
                targetCommand.Before = this.Before == null ? [] : new List<string>(this.Before);
                targetCommand.After = this.After == null ? [] : new List<string>(this.After);
                targetCommand.ValidationErrors = this.ValidationErrors.ToDictionary(entry => entry.Key, entry => new List<string>(entry.Value));
            }
        }
        public void SetHttpRequest(HttpRequest httpRequest)
        {
            string httpIterationName = this.Name ?? string.Empty;
            HttpRequest = httpRequest != null && httpRequest.IsValid ? httpRequest : throw new InvalidLPSEntityException($"In the HTTP iteration '{httpIterationName}', the referenced LPS Entity of type {typeof(HttpRequest)} is either null or invalid.");
            HttpRequests = Array.AsReadOnly(new[] { HttpRequest });
            IsRequestSequence = false;
            BaseUrl = null;
        }
        public void SetHttpRequests(IEnumerable<HttpRequest> requests, string baseUrl)
        {
            ArgumentNullException.ThrowIfNull(requests);
            var ordered = requests.ToArray();
            if (ordered.Length == 0 || ordered.Any(request => request == null || !request.IsValid))
                throw new InvalidLPSEntityException($"Iteration '{Name}' requires at least one valid HTTP request.");
            if (ordered.Select(request => request.Id).Distinct().Count() != ordered.Length)
                throw new InvalidLPSEntityException($"Requests in iteration '{Name}' require distinct identities.");
            HttpRequests = Array.AsReadOnly(ordered);
            foreach (var request in ordered)
                request.CaptureEveryResponse = true;
            HttpRequest = ordered[0];
            BaseUrl = baseUrl;
            IsRequestSequence = true;
        }
        private void Setup(SetupCommand command)
        {
            //Set the inherited properties through the parent entity setupcommand
            var IterationSetUpCommand = new Iteration.SetupCommand() { Id = command.Id, Name = command.Name };
            base.Setup(IterationSetUpCommand);
            var validator = new Validator(this, command, _ifEvaluator, _logger, _runtimeOperationIdProvider);
            if (command.IsValid && IterationSetUpCommand.IsValid)
            {
                this.StartupDelay = command.StartupDelay;
                this.MaximizeThroughput = command.MaximizeThroughput.Value;
                this.Mode = command.Mode;
                this.RequestCount = command.RequestCount;
                this.Duration = command.Duration;
                this.CoolDownTime = command.CoolDownTime;
                this.BatchSize = command.BatchSize;
                this.SkipIf = command.SkipIf;
                this.Before = command.Before ?? new List<string>();
                this.After = command.After ?? new List<string>();
                this.FailureRules = command.FailureRules.ToList();
                this.TerminationRules = command.TerminationRules.ToList();
                this.IsValid = true;
            }
            else
            {
                this.IsValid = false;
                validator.PrintValidationErrors();
            }
        }

        public object Clone()
        {
            HttpIteration clone = new(_ifEvaluator, _logger, _runtimeOperationIdProvider);
            if (this.IsValid)
            {
                clone.Id = this.Id;
                clone.Name = this.Name;
                clone.StartupDelay = this.StartupDelay;
                clone.RequestCount = this.RequestCount;
                clone.Mode = this.Mode;
                if (IsRequestSequence)
                    clone.SetHttpRequests(HttpRequests.Select(request => (HttpRequest)request.Clone()), BaseUrl);
                else
                    clone.SetHttpRequest((HttpRequest)this.HttpRequest.Clone());
                clone.Duration = this.Duration;
                clone.CoolDownTime = this.CoolDownTime;
                clone.BatchSize = this.BatchSize;
                clone.MaximizeThroughput = this.MaximizeThroughput;
                clone.SkipIf = this.SkipIf;
                clone.Before = this.Before == null ? new List<string>() : new List<string>(this.Before);
                clone.After = this.After == null ? new List<string>() : new List<string>(this.After);
                clone.TerminationRules = [.. this.TerminationRules];
                clone.FailureRules = [.. this.FailureRules];
                clone.IsValid = true;
            }
            return clone;
        }
    }
}
