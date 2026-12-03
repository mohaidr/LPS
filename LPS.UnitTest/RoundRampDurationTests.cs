using System.CommandLine;
using System.Globalization;
using AutoMapper;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using LPS.Infrastructure.Common;
using LPS.UI.Common.DTOs;
using LPS.UI.Common;
using LPS.UI.Core.LPSCommandLine;
using LPS.UI.Core.LPSCommandLine.Bindings;
using LPS.UI.Core.LPSValidators;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace LPS.UnitTest;

public class RoundRampDurationTests
{
    private static IMapper CreateMapper()
    {
        return new MapperConfiguration(configuration => configuration.AddProfile(
            new global::LPS.AutoMapper.DtoToCommandProfile(new TestResolver(), "session")), NullLoggerFactory.Instance).CreateMapper();
    }

    private sealed class TestResolver : IPlaceholderResolverService
    {
        public Task<T> ResolvePlaceholdersAsync<T>(string input, string sessionId, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(input))
                return Task.FromResult(default(T)!);
            var resolved = input.Replace("$seconds", "2.1406941").Replace("$users", "3").Replace("$sequential", "true");
            return Task.FromResult((T)Convert.ChangeType(resolved, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture));
        }
    }

    [Theory]
    [InlineData("2.139", "3", 713)]
    [InlineData("2.1406941", "3", 714)]
    [InlineData("2.145", "3", 715)]
    [InlineData("0.435", "3", 145)]
    [InlineData("1.4", "100", 14)]
    [InlineData("0.501", "2", 251)]
    [InlineData("1.001", "2", 501)]
    [InlineData("0.001", "2", 1)]
    [InlineData("0.001", "3", 0)]
    [InlineData("100", "1000", 100)]
    [InlineData("10", "1", 10000)]
    [InlineData("10", "10", 1000)]
    [InlineData("$seconds", "$users", 714)]
    public void Mapping_CalculatesRoundedArrivalDelay(string duration, string clients, int expected)
    {
        var dto = new RoundDto { Name = "Ramp", RampDuration = duration, NumberOfClients = clients };
        var command = CreateMapper().Map<Round.SetupCommand>(dto);

        Assert.Equal(expected, command.ArrivalDelay);
        var round = new Round(command, Mock.Of<ILogger>(), Mock.Of<IMetricsDataMonitor>(), Mock.Of<IRuntimeOperationIdProvider>());
        Assert.True(round.IsValid);
        var schedule = RoundScheduleBuilder.Build(round).ToArray();
        Assert.Equal(command.NumberOfClients, schedule.Length);
        Assert.Equal((long)(schedule.Length - 1) * expected, schedule.Last().ArrivalOffsetMs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("123")]
    public void Mapping_WithoutRampDuration_PreservesArrivalDelay(string? delay)
    {
        var dto = new RoundDto { Name = "Existing", NumberOfClients = "3", ArrivalDelay = delay };
        Assert.Equal(delay == null ? 0 : int.Parse(delay), CreateMapper().Map<Round.SetupCommand>(dto).ArrivalDelay);
    }

    [Theory]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("NaN", null)]
    [InlineData("Infinity", null)]
    [InlineData("invalid", null)]
    [InlineData("1", "0")]
    [InlineData("1", "100")]
    public void Validation_RejectsInvalidDurationAndConflictingArrivalDelay(string duration, string? delay)
    {
        var dto = new RoundDto { Name = "Ramp", RampDuration = duration, ArrivalDelay = delay };
        Assert.Contains(new RoundValidator(dto).Validate().Errors, error => error.PropertyName == nameof(RoundDto.RampDuration));
        Assert.Throws<AutoMapperMappingException>(() => CreateMapper().Map<Round.SetupCommand>(dto));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Validation_RejectsUnsupportedLoadProfiles(bool sequential)
    {
        var dto = new RoundDto
        {
            Name = "Ramp", RampDuration = "30", RunClientsSequentially = sequential.ToString(),
            Stages = sequential ? null : [new StageDto { NumberOfClients = "3", ArrivalDelay = "0" }]
        };
        Assert.Contains(new RoundValidator(dto).Validate().Errors, error => error.PropertyName == nameof(RoundDto.RampDuration));
        Assert.Throws<AutoMapperMappingException>(() => CreateMapper().Map<Round.SetupCommand>(dto));
    }

    [Fact]
    public void Calculation_RejectsOverflowAndInvalidResolvedClientCounts()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ArrivalTiming.CalculateArrivalDelay(decimal.MaxValue, 2));
        Assert.Equal(int.MaxValue, ArrivalTiming.CalculateArrivalDelay(4294967.294m, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArrivalTiming.CalculateArrivalDelay(4294967.295m, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => ArrivalTiming.CalculateArrivalDelay(1, 0));
        var dto = new RoundDto { Name = "Ramp", NumberOfClients = "2", RampDuration = "4294967.295" };
        Assert.Contains(new RoundValidator(dto).Validate().Errors, error => error.PropertyName == nameof(RoundDto.RampDuration));
    }

    [Fact]
    public void YamlJsonAndDeepCopy_PreserveDurationWithoutIntroducingArrivalDelay()
    {
        var dto = SerializationHelper.DeserializeFromYaml<RoundDto>("name: Ramp\nnumberOfClients: $users\nrampDuration: $seconds\n");
        dto.DeepCopy(out var copy);
        foreach (var candidate in new[] { dto, copy,
            SerializationHelper.Deserialize<RoundDto>(SerializationHelper.Serialize(dto)),
            SerializationHelper.DeserializeFromYaml<RoundDto>(SerializationHelper.SerializeToYaml(dto)) })
        {
            Assert.True(new RoundValidator(candidate).Validate().IsValid);
            Assert.Equal("$seconds", candidate.RampDuration);
            Assert.Null(candidate.ArrivalDelay);
            Assert.Equal(714, CreateMapper().Map<Round.SetupCommand>(candidate).ArrivalDelay);
        }
    }

    [Theory]
    [InlineData("2.1406941", "3", 714)]
    [InlineData("$seconds", "$users", 714)]
    [InlineData("0.435", "3", 145)]
    [InlineData("1.4", "100", 14)]
    [InlineData("0.501", "2", 251)]
    [InlineData("1.001", "2", 501)]
    [InlineData("0.001", "2", 1)]
    [InlineData("0.001", "3", 0)]
    [InlineData("10", "1", 10000)]
    [InlineData("10", "10", 1000)]
    public void Stages_MapMixedTimingAndIncludePausesInSchedule(string duration, string clients, int expected)
    {
        var dto = new RoundDto
        {
            Name = "Mixed",
            Stages = [
                new StageDto { NumberOfClients = "2", ArrivalDelay = "100", StartupDelay = "50" },
                new StageDto { NumberOfClients = clients, RampDuration = duration, StartupDelay = "300" }
            ]
        };
        Assert.True(new RoundValidator(dto).Validate().IsValid);
        var command = CreateMapper().Map<Round.SetupCommand>(dto);
        Assert.Equal(expected, command.Stages[1].ArrivalDelay);
        var round = new Round(command, Mock.Of<ILogger>(), Mock.Of<IMetricsDataMonitor>(), Mock.Of<IRuntimeOperationIdProvider>());
        Assert.True(round.IsValid);
        var schedule = RoundScheduleBuilder.Build(round).ToArray();
        Assert.Equal(50, schedule[0].ArrivalOffsetMs);
        Assert.Equal(150, schedule[1].ArrivalOffsetMs);
        Assert.Equal(450, schedule[2].ArrivalOffsetMs);
        Assert.Equal(450L + (command.Stages[1].NumberOfClients - 1L) * expected, schedule.Last().ArrivalOffsetMs);
    }

    [Theory]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("NaN", null)]
    [InlineData("Infinity", null)]
    [InlineData("4294967.295", null)]
    [InlineData("1", "0")]
    [InlineData("1", "100")]
    public void Stages_RejectInvalidDurationsAndConflictingDelays(string duration, string? delay)
    {
        var dto = new RoundDto
        {
            Name = "Mixed",
            Stages = [new StageDto { NumberOfClients = "2", RampDuration = duration, ArrivalDelay = delay }]
        };
        Assert.Contains(new RoundValidator(dto).Validate().Errors, error => error.PropertyName == "Stages[0].RampDuration");
        Assert.ThrowsAny<ArgumentException>(() => CreateMapper().Map<Round.SetupCommand>(dto));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("$sequential")]
    public void Stages_RejectSequentialClientsIncludingResolvedVariables(string sequential)
    {
        var dto = new RoundDto
        {
            Name = "Mixed", RunClientsSequentially = sequential,
            Stages = [new StageDto { NumberOfClients = "3", RampDuration = "1" }]
        };
        if (sequential == "true")
            Assert.Contains(new RoundValidator(dto).Validate().Errors, error => error.PropertyName == "Stages[0]");
        Assert.Throws<ArgumentException>(() => CreateMapper().Map<Round.SetupCommand>(dto));
    }

    [Fact]
    public void Stages_YamlJsonAndDeepCopyPreserveIndependentTiming()
    {
        var dto = SerializationHelper.DeserializeFromYaml<RoundDto>(
            "name: Mixed\nstages:\n- numberOfClients: 2\n  arrivalDelay: 100\n- numberOfClients: $users\n  rampDuration: $seconds\n  startupDelay: 300\n");
        dto.DeepCopy(out var copy);
        Assert.NotSame(dto.Stages[1], copy.Stages[1]);
        foreach (var candidate in new[] { dto, copy,
            SerializationHelper.Deserialize<RoundDto>(SerializationHelper.Serialize(dto)),
            SerializationHelper.DeserializeFromYaml<RoundDto>(SerializationHelper.SerializeToYaml(dto)) })
        {
            Assert.True(new RoundValidator(candidate).Validate().IsValid);
            Assert.Null(candidate.Stages[0].RampDuration);
            Assert.Equal("100", candidate.Stages[0].ArrivalDelay);
            Assert.Equal("$seconds", candidate.Stages[1].RampDuration);
            Assert.Null(candidate.Stages[1].ArrivalDelay);
            Assert.Equal(714, CreateMapper().Map<Round.SetupCommand>(candidate).Stages[1].ArrivalDelay);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cli_BindsRampDurationAndKeepsIterationDurationSeparate(bool roundCommand)
    {
        var command = new RootCommand();
        RoundDto? boundRound = null;
        if (roundCommand)
        {
            CommandLineOptions.AddOptionsToCommand(command, typeof(CommandLineOptions.LPSRoundCommandOptions));
            command.SetHandler(dto => boundRound = dto, new RoundCommandBinder());
        }
        else
        {
            CommandLineOptions.AddOptionsToCommand(command, typeof(CommandLineOptions.LPSCommandOptions));
            command.SetHandler(dto => boundRound = Assert.Single(dto.Rounds), new CommandBinder());
        }
        var args = roundCommand ? "--name Ramp --numberofclients 3 --rampduration 2.145"
            : "--url https://example.test --numberofclients 3 --rampduration 2.145 --duration 20 --iterationmode D";

        Assert.Equal(0, await command.InvokeAsync(args));
        Assert.NotNull(boundRound);
        Assert.Equal("2.145", boundRound.RampDuration);
        Assert.Null(boundRound.ArrivalDelay);
        Assert.Equal(715, CreateMapper().Map<Round.SetupCommand>(boundRound).ArrivalDelay);
        if (!roundCommand)
            Assert.Equal("20", Assert.Single(boundRound.Iterations).Duration);
        await command.InvokeAsync(args + " --arrivaldelay 0");
        Assert.Contains(new RoundValidator(boundRound!).Validate().Errors, error => error.PropertyName == nameof(RoundDto.RampDuration));
    }
}
