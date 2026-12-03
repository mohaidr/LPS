using LPS.Domain;
using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using FluentValidation;
using LPS.UI.Common.DTOs;
using LPS.UI.Common;
using System.Globalization;

namespace LPS.UI.Core.LPSValidators
{
    internal partial class RoundValidator : CommandBaseValidator<RoundDto>
    {
        readonly RoundDto _roundDto;
        public RoundValidator(RoundDto roundDto)
        {
            ArgumentNullException.ThrowIfNull(roundDto);

            _roundDto = roundDto;

            RuleFor(dto => dto.Name)
                .NotNull()
                .WithMessage("The 'Name' must be a non-null value")
                .NotEmpty()
                .WithMessage("The 'Name' must not be empty")
                .Must(name =>
                {
                    // Allow valid names or placeholders
                    return (!string.IsNullOrEmpty(name) && name.StartsWith("$")) || NameRegex().IsMatch(name ?? string.Empty);
                })
                .WithMessage("The 'Name' must either start with '$' (for placeholders) or match the pattern: only alphanumeric characters, spaces, underscores, periods, and dashes are allowed")
                .Length(1, 60)
                .WithMessage("The 'Name' should be between 1 and 60 characters");

            RuleFor(dto => dto.BaseUrl)
                .Must(url =>
                {
                    // Allow valid URLs or placeholders
                    return string.IsNullOrEmpty(url) || url.StartsWith("$") || Uri.TryCreate(url, UriKind.Absolute, out Uri result)
                        && (result.Scheme == Uri.UriSchemeHttp || result.Scheme == Uri.UriSchemeHttps);
                })
                .When(dto => !string.IsNullOrEmpty(dto.BaseUrl))
                .WithMessage("The 'BaseUrl' must be a valid URL according to RFC 3986 or a placeholder starting with '$'");


            // Validation for Iterations
            RuleFor(dto => dto.Iterations)
                .Must(HaveUniqueIterationNames)
                .WithMessage("The Iteration 'Name' must be unique.")
                .ForEach(iteration =>
                {
                    iteration.SetValidator(new IterationValidator(new HttpIterationDto()));
                });

            RuleFor(dto => dto.StartupDelay)
                .Must(startupDelay =>
                {
                    // Allow valid numeric values or placeholders
                    return (int.TryParse(startupDelay, out int parsedValue) && parsedValue >= 0) || string.IsNullOrEmpty(startupDelay) || startupDelay.StartsWith("$");
                })
                .WithMessage("The 'StartupDelay' must be greater than or equal to 0 or a placeholder starting with '$'");

            RuleFor(dto => dto.NumberOfClients)
                .NotNull()
                .WithMessage("The 'Number Of Clients' must not be null.")
                .Must(numberOfClients =>
                {
                    // Allow valid numeric values or placeholders
                    return (!string.IsNullOrEmpty(numberOfClients) && numberOfClients.StartsWith("$"))
                        || int.TryParse(numberOfClients, out int parsedValue) && parsedValue > 0;
                })
                .WithMessage("The 'Number Of Clients' must be a positive integer or a placeholder starting with '$'");

            RuleFor(dto => dto.ArrivalDelay)
            .Must(arrivalDelay =>
            {
                // Allow valid numeric values or placeholders
                return (string.IsNullOrEmpty(arrivalDelay) || int.TryParse(arrivalDelay, out int parsedValue) && parsedValue >= 0) || (!string.IsNullOrEmpty(arrivalDelay) && arrivalDelay.StartsWith("$"));
            })
            .WithMessage("The 'Arrival Delay' must be greater than or equal to 0 or a placeholder starting with '$'");

            RuleFor(dto => dto.RampDuration)
                .Must(IsValidRampDuration)
                .WithMessage("The 'Ramp Duration' must be a positive number of seconds or a placeholder starting with '$'")
                .Must((dto, value) => string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(dto.ArrivalDelay))
                .WithMessage("Specify either 'Ramp Duration' or 'Arrival Delay', not both")
                .Must((dto, value) => string.IsNullOrWhiteSpace(value) || dto.Stages == null || dto.Stages.Count == 0)
                .WithMessage("Specify 'Ramp Duration' on each stage instead of the round when using stages")
                .Must((dto, value) => string.IsNullOrWhiteSpace(value) || !string.Equals(dto.RunClientsSequentially, "true", StringComparison.OrdinalIgnoreCase))
                .WithMessage("'Ramp Duration' cannot be combined with sequential clients")
                .Must((dto, value) => HasSupportedArrivalDelay(value, dto.NumberOfClients))
                .WithMessage("The calculated 'Arrival Delay' exceeds the supported range");

            RuleFor(dto => dto.DelayClientCreationUntilIsNeeded)
                .Must(value =>
                {
                    // Allow valid boolean values or placeholders
                    return string.IsNullOrEmpty(value) || value.StartsWith("$") || bool.TryParse(value, out _);
                })
                .WithMessage("'Delay Client Creation Until Is Needed' must be 'true', 'false', or a placeholder starting with '$'");

            RuleFor(dto => dto.RunInParallel)
            .Must(value =>
            {
                // Allow valid boolean values or placeholders
                return string.IsNullOrEmpty(value) 
                || value.StartsWith("$") 
                || bool.TryParse(value, out _);
            })
            .WithMessage("'Run In Parallel' must be 'true', 'false', or a placeholder starting with '$'");

            RuleFor(dto => dto.RunClientsSequentially)
            .Must(value =>
            {
                return string.IsNullOrEmpty(value)
                || value.StartsWith("$")
                || bool.TryParse(value, out _);
            })
            .WithMessage("'Run Clients Sequentially' must be 'true', 'false', or a placeholder starting with '$'");

            // Validate stages if provided
            RuleForEach(dto => dto.Stages)
                .Must((dto, stage) => string.IsNullOrWhiteSpace(stage.RampDuration)
                    || !string.Equals(dto.RunClientsSequentially, "true", StringComparison.OrdinalIgnoreCase))
                .WithMessage("Stage 'RampDuration' cannot be combined with sequential clients")
                .ChildRules(stage =>
                {
                    stage.RuleFor(s => s.NumberOfClients)
                        .NotEmpty().WithMessage("Stage 'NumberOfClients' must not be empty")
                        .Must(v => (!string.IsNullOrEmpty(v) && v.StartsWith("$")) || (int.TryParse(v, out int n) && n > 0))
                        .WithMessage("Stage 'NumberOfClients' must be a positive integer or a placeholder starting with '$'");

                    stage.RuleFor(s => s.ArrivalDelay)
                        .Must(v => string.IsNullOrEmpty(v) || v.StartsWith("$") || (int.TryParse(v, out int n) && n >= 0))
                        .WithMessage("Stage 'ArrivalDelay' must be a non-negative integer or a placeholder starting with '$'");

                    stage.RuleFor(s => s.RampDuration)
                        .Must(IsValidRampDuration)
                        .WithMessage("Stage 'RampDuration' must be a positive number of seconds or a placeholder starting with '$'")
                        .Must((s, value) => string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(s.ArrivalDelay))
                        .WithMessage("Specify either stage 'RampDuration' or 'ArrivalDelay', not both")
                        .Must((s, value) => HasSupportedArrivalDelay(value, s.NumberOfClients))
                        .WithMessage("The calculated stage 'ArrivalDelay' exceeds the supported range");

                    stage.RuleFor(s => s.StartupDelay)
                        .Must(v => string.IsNullOrEmpty(v) || v.StartsWith("$") || (int.TryParse(v, out int n) && n >= 0))
                        .WithMessage("Stage 'StartupDelay' must be a non-negative integer or a placeholder starting with '$'");
                })
                .When(dto => dto.Stages != null && dto.Stages.Count > 0);
        }

        private static bool IsValidRampDuration(string? value) =>
            string.IsNullOrWhiteSpace(value) || value.StartsWith("$")
            || (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0);

        private static bool HasSupportedArrivalDelay(string? duration, string clientsValue)
        {
            if (!decimal.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0
                || !int.TryParse(clientsValue, out var clients) || clients <= 0)
                return true;
            try
            {
                ArrivalTiming.CalculateArrivalDelay(seconds, clients);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        private bool HaveUniqueIterationNames(IList<HttpIterationDto> iterations)
        {
            if (iterations == null) return true;

            // Check for duplicate names in the provided rounds list
            var iterationsNames = iterations.Select(iteration => iteration.Name).ToList();
            return iterationsNames.Count == iterationsNames.Distinct(StringComparer.OrdinalIgnoreCase).Count();
        }
        public override RoundDto Dto { get { return _roundDto; } }

        [GeneratedRegex("^[a-zA-Z0-9 _.-]+$")]
        private static partial Regex NameRegex();
    }
}
