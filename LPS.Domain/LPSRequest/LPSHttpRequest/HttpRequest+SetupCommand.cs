#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LPS.Domain.Common.Interfaces;
using LPS.Domain.Domain.Common.Exceptions;
using LPS.Domain.LPSFlow.LPSHandlers;
using LPS.Domain.LPSRequest.LPSHttpRequest;
using LPS.Domain.LPSSession;
using Newtonsoft.Json;
using YamlDotNet.Serialization;

namespace LPS.Domain
{

    public partial class HttpRequest
    {
        new public class SetupCommand : ICommand<HttpRequest>, IValidCommand<HttpRequest>
        {
            #pragma warning disable CS8618 // Non-nullable members are populated by deserialization or command construction before validation.
            public SetupCommand()
            #pragma warning restore CS8618 // Non-nullable members are populated by deserialization or command construction before validation.
            {
                HttpVersion = "2.0";
                DownloadHtmlEmbeddedResources = false;
                SaveResponse = false;
                HttpHeaders = [];
                Before = [];
                After = [];
                ValidationErrors = new Dictionary<string, List<string>>();
            }
            public Guid? Id { get; set; }
            public string? Name { get; set; }
            public int ThinkTime { get; set; }
            public URL Url { get; set; }
            public RequestSequenceUrl? SequenceUrl { get; set; }
            public string HttpMethod { get; set; }
            public string HttpVersion { get; set; }
            public string SkipIf { get; set; }
            public List<string> Before { get; set; }
            public List<string> After { get; set; }
            public RetryPolicy? Retry { get; set; }
            public Dictionary<string, string> HttpHeaders { get; set; }
            public Payload? Payload { get; protected set; }
            public bool? DownloadHtmlEmbeddedResources { get; set; }
            public bool? SaveResponse { get; set; }
            public bool? CaptureEveryResponse { get; set; } = true;
            public bool? SupportH2C { get; set; }
            public string? ClientCertificatePath { get; set; }
            public string? ClientCertificatePassword { get; set; }

            public bool IsValid { get; set; }
            public IDictionary<string, List<string>> ValidationErrors { get; set; }
            public void Execute(HttpRequest entity)
            {
                ArgumentNullException.ThrowIfNull(entity);
                entity?.Setup(this);
            }

            public void Copy(SetupCommand targetCommand)
            {
                targetCommand.Id = this.Id;
                targetCommand.Name = this.Name;
                targetCommand.ThinkTime = this.ThinkTime;
                targetCommand.Url = this.Url;
                targetCommand.SequenceUrl = this.SequenceUrl;
                targetCommand.HttpMethod = this.HttpMethod;
                targetCommand.HttpVersion = this.HttpVersion;
                targetCommand.SkipIf = this.SkipIf;
                targetCommand.Before = this.Before == null ? [] : new List<string>(this.Before);
                targetCommand.After = this.After == null ? [] : new List<string>(this.After);
                targetCommand.Retry = this.Retry == null
                    ? null
                    : new RetryPolicy
                    {
                        If = this.Retry.If,
                        StopIf = this.Retry.StopIf,
                        MaxRetries = this.Retry.MaxRetries,
                        Strategy = this.Retry.Strategy,
                        DelayInMs = this.Retry.DelayInMs,
                        MaxDelayInMs = this.Retry.MaxDelayInMs
                    };
                targetCommand.HttpHeaders = new Dictionary<string, string>(this.HttpHeaders);
                targetCommand.Payload = this.Payload;
                targetCommand.DownloadHtmlEmbeddedResources = this.DownloadHtmlEmbeddedResources;
                targetCommand.SaveResponse = this.SaveResponse;
                targetCommand.CaptureEveryResponse = this.CaptureEveryResponse;
                targetCommand.SupportH2C = this.SupportH2C;
                targetCommand.ClientCertificatePath = this.ClientCertificatePath;
                targetCommand.ClientCertificatePassword = this.ClientCertificatePassword;
                targetCommand.IsValid = this.IsValid;
                targetCommand.ValidationErrors = this.ValidationErrors?.ToDictionary(entry => entry.Key, entry => new List<string>(entry.Value))
                    ?? new Dictionary<string, List<string>>();
            }
        }

        public void SetCapture(CaptureHandler capture) 
        {
            if (capture != null && capture.IsValid)
            {
                this.Capture = capture;
            }
            else
            {
                _logger.Log(_runtimeOperationIdProvider.OperationId, $"The referenced LPS Entity of type {typeof(CaptureHandler)} is either null or invalid.", LPSLoggingLevel.Error);
                throw new InvalidLPSEntityException($"The referenced LPS Entity of type {typeof(CaptureHandler)} is either null or invalid.");
            }
        }

        protected void Setup(SetupCommand command)
        {
            //Set the inherited properties through the parent entity setup command
            var requestSetUpCommand = new Request.SetupCommand() { Id = command.Id };
            base.Setup(requestSetUpCommand);
            //TODO: DeepCopy and then send the copy item instead of the original command for further protection 
            var validator = new Validator(this, command, _logger, _runtimeOperationIdProvider);
            if (command.IsValid && requestSetUpCommand.IsValid)
            {
                this.HttpMethod = command.HttpMethod;
                this.Name = command.Name;
                this.ThinkTime = command.ThinkTime;
                this.HttpVersion = command.HttpVersion;
                this.SkipIf = command.SkipIf;
                this.Before = command.Before ?? new List<string>();
                this.After = command.After ?? new List<string>();

                // Only materialize a retry policy when a 'retry' block was actually configured. A missing
                // block means "no retries" (Retry stays null). When a block IS present, 'if' is optional and
                // defaults to true (retry unconditionally, subject to stopIf/maxRetries).
                this.Retry = command.Retry == null
                    ? null
                    : new RetryPolicy
                    {
                        If = string.IsNullOrWhiteSpace(command.Retry.If) ? "true" : command.Retry.If,
                        StopIf = command.Retry.StopIf ?? string.Empty,
                        MaxRetries = command.Retry.MaxRetries ?? 1,
                        Strategy = command.Retry.Strategy,
                        DelayInMs = command.Retry.DelayInMs,
                        MaxDelayInMs = command.Retry.MaxDelayInMs
                    };
                this.Url = new URL(command.Url.Url);
                this.SequenceUrl = command.SequenceUrl;
                if (command.Payload?.Type == Payload.PayloadType.Raw)
                {
                    this.Payload = Payload.CreateRaw(command.Payload.RawValue);
                }
                else if (command.Payload?.Type == Payload.PayloadType.Multipart)
                {
                    this.Payload = Payload.CreateMultipart(command.Payload.Multipart.Fields, command.Payload.Multipart.Files);
                }
                else if (command.Payload?.Type == Payload.PayloadType.Binary)
                {
                    this.Payload = Payload.CreateBinary(command.Payload.BinaryValue);
                }

                this.HttpHeaders = [];
                this.DownloadHtmlEmbeddedResources = command.DownloadHtmlEmbeddedResources.HasValue ? command.DownloadHtmlEmbeddedResources.Value : false;
                this.SaveResponse = command.SaveResponse ?? false;
                this.CaptureEveryResponse = command.CaptureEveryResponse ?? true;
                this.SupportH2C = command.SupportH2C;
                this.ClientCertificatePath = command.ClientCertificatePath;
                this.ClientCertificatePassword = command.ClientCertificatePassword;
                if (command.HttpHeaders != null)
                {
                    foreach (var header in command.HttpHeaders)
                    {
                        this.HttpHeaders.Add(header.Key, header.Value);
                    }
                }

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
            HttpRequest clone = new(_logger, _runtimeOperationIdProvider);
            if (this.IsValid)
            {
                clone.Id = this.Id;
                clone.Name = this.Name;
                clone.ThinkTime = this.ThinkTime;
                clone.CaptureEveryResponse = this.CaptureEveryResponse;
                clone.SequenceUrl = this.SequenceUrl;
                clone.HttpMethod = this.HttpMethod;
                clone.HttpVersion = this.HttpVersion;
                clone.SkipIf = this.SkipIf;
                clone.Retry = this.Retry == null
                    ? null
                    : new RetryPolicy
                    {
                        If = this.Retry.If,
                        StopIf = this.Retry.StopIf,
                        MaxRetries = this.Retry.MaxRetries,
                        Strategy = this.Retry.Strategy,
                        DelayInMs = this.Retry.DelayInMs,
                        MaxDelayInMs = this.Retry.MaxDelayInMs
                    };
                clone.Url = this.Url; // intentionally not doing deep clone here. TODO: review performence and then implement deep clone
                clone.Payload = this.Payload; // intentionally not doing deep clone here TODO: review performence and then implement deep clone
                clone.SaveResponse = this.SaveResponse;
                clone.SupportH2C = this.SupportH2C;
                clone.ClientCertificatePath = this.ClientCertificatePath;
                clone.ClientCertificatePassword = this.ClientCertificatePassword;
                clone.Capture = (CaptureHandler?)this.Capture?.Clone();
                clone.Before = this.Before == null ? new List<string>() : new List<string>(this.Before);
                clone.After = this.After == null ? new List<string>() : new List<string>(this.After);
                clone.HttpHeaders = [];
                if (this.HttpHeaders != null)
                {
                    foreach (var header in this.HttpHeaders)
                    {
                        clone.HttpHeaders.Add(header.Key, header.Value);
                    }
                }
                clone.IsValid = true;
            }
            return clone;
        }
    }
}
