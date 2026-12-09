using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using LPS.Domain.Common.Interfaces;
using Moq;
using Spectre.Console;

namespace LPS.UnitTest;

[CollectionDefinition("Warmup stdout", DisableParallelization = true)]
public sealed class WarmUpConsoleCollection { }

[Collection("Warmup stdout")]
public sealed class WarmUpServiceTests : IDisposable
{
    private readonly IAnsiConsole _originalConsole = AnsiConsole.Console;
    private readonly StringWriter _output = new();
    private readonly List<string> _messages = new();
    private readonly Mock<ILogger> _logger = new();

    public WarmUpServiceTests()
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(_output),
            Ansi = AnsiSupport.No
        });
        console.Profile.Width = 512;
        AnsiConsole.Console = console;
        _logger.Setup(logger => logger.LogAsync(It.IsAny<string>(), It.IsAny<LPSLoggingLevel>(), It.IsAny<CancellationToken>()))
            .Callback<string, LPSLoggingLevel, CancellationToken>((message, _, _) => _messages.Add(message))
            .Returns(Task.CompletedTask);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task WarmUp_ReportsElapsedTimeForEveryResponseIncludingNonSuccess(HttpStatusCode status)
    {
        using var client = new HttpClient(new Handler(async token =>
        {
            await Task.Delay(50, token);
            return new HttpResponseMessage(status);
        }));
        using var service = new WarmUpService(_logger.Object, client);

        var result = await service.TryWarmUpAsync(new[] { "https://warmup.test" }, requestsPerHost: 2);

        Assert.True(result);
        Assert.Equal(2, _messages.Count);
        Assert.All(_messages, message => Assert.Contains($"completed with {(int)status} {status}", message));
        AssertElapsedTimes();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarmUp_ReportsElapsedTimeForFailuresAndTimeouts(bool timeout)
    {
        using var client = new HttpClient(new Handler(async token =>
        {
            await Task.Delay(timeout ? Timeout.Infinite : 50, token);
            throw new HttpRequestException("Simulated warmup failure.");
        }));
        using var service = new WarmUpService(_logger.Object, client);

        var result = await service.TryWarmUpAsync(new[] { "https://warmup.test" },
            requestsPerHost: 1, timeout: TimeSpan.FromMilliseconds(100));

        Assert.False(result);
        Assert.Contains(timeout ? "timed out" : "failed", Assert.Single(_messages));
        AssertElapsedTimes();
    }

    private void AssertElapsedTimes()
    {
        var matches = Regex.Matches(_output.ToString(), @"elapsed: (\d+(?:[.,]\d+)?) ms");
        Assert.Equal(_messages.Count, matches.Count);
        for (var index = 0; index < matches.Count; index++)
        {
            var duration = matches[index].Groups[1].Value;
            Assert.True(double.Parse(duration, CultureInfo.CurrentCulture) >= 25, $"Unexpected warmup duration: {duration} ms");
            Assert.Contains($"elapsed: {duration} ms", _messages[index]);
        }
    }

    public void Dispose()
    {
        AnsiConsole.Console = _originalConsole;
        _output.Dispose();
    }

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(token);
    }
}
