using System.CommandLine;
using LPS.Domain.Common.Interfaces;
using LPS.UI.Core.LPSCommandLine;
using LPS.UI.Core.LPSCommandLine.Commands;
using Moq;

namespace LPS.UnitTest
{
    public class CommandLineManagerTests
    {
        [Theory]
        [InlineData(null, null)]
        [InlineData("chromium", "chromium")]
        [InlineData("chrome", "chrome")]
        [InlineData("edge", "edge")]
        public void RecordCommand_ParsesBrowserAndPreservesExistingArguments(string? browser, string? expected)
        {
            var root = new RootCommand();
            _ = new RecordCliCommand(root, Mock.Of<ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());
            var args = new List<string> { "record", "recording.yaml", "--url", "https://example.test", "--only-host", "example.test" };
            if (browser != null) args.AddRange(["--browser", browser]);

            var result = root.Parse(args.ToArray());

            Assert.Empty(result.Errors);
            Assert.Equal(expected, result.GetValueForOption(CommandLineOptions.LPSRecordCommandOptions.BrowserOption));
            Assert.False(result.GetValueForOption(CommandLineOptions.LPSRecordCommandOptions.EnableAutomationOption));
            Assert.Equal("recording.yaml", result.GetValueForArgument(CommandLineOptions.LPSRecordCommandOptions.OutputFileArgument));
            Assert.Equal("https://example.test", result.GetValueForOption(CommandLineOptions.LPSRecordCommandOptions.UrlOption));
            Assert.Equal(["example.test"], result.GetValueForOption(CommandLineOptions.LPSRecordCommandOptions.OnlyHostOption));
        }

        [Theory]
        [InlineData("firefox")]
        [InlineData("msedge")]
        [InlineData("--headless")]
        [InlineData(null)]
        public void RecordCommand_RejectsUnsupportedOrMissingBrowser(string? value)
        {
            var root = new RootCommand();
            _ = new RecordCliCommand(root, Mock.Of<ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());

            var result = root.Parse(value == null ? ["record", "--browser"] : ["record", "--browser", value]);

            Assert.NotEmpty(result.Errors);
        }

        [Theory]
        [InlineData("chromium")]
        [InlineData("chrome")]
        [InlineData("edge")]
        public void RecordCommand_AllowsNativeRecordingWithSelectedBrowser(string browser)
        {
            var root = new RootCommand();
            _ = new RecordCliCommand(root, Mock.Of<ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());

            var result = root.Parse(["record", "recording.yaml", "--native", "--browser", browser]);

            Assert.Empty(result.Errors);
            Assert.True(result.GetValueForOption(CommandLineOptions.LPSRecordCommandOptions.NativeOption));
            Assert.Equal(browser, result.GetValueForOption(CommandLineOptions.LPSRecordCommandOptions.BrowserOption));
        }

        [Fact]
        public void RecordCommand_RejectsNativeHeadlessCombination()
        {
            var root = new RootCommand();
            _ = new RecordCliCommand(root, Mock.Of<ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());

            var result = root.Parse(["record", "--native", "--headless"]);

            Assert.Contains(result.Errors, error => error.Message.Contains("--native cannot be combined with --headless"));
        }

        [Theory]
        [InlineData("chromium")]
        [InlineData("chrome")]
        [InlineData("edge")]
        public void RecordCommand_AllowsEnablingAutomationReportingWithSelectedBrowser(string browser)
        {
            var root = new RootCommand();
            _ = new RecordCliCommand(root, Mock.Of<ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());

            var result = root.Parse(["record", "recording.yaml", "--enable-automation", "--browser", browser]);

            Assert.Empty(result.Errors);
            Assert.True(result.GetValueForOption(CommandLineOptions.LPSRecordCommandOptions.EnableAutomationOption));
            Assert.Equal(browser, result.GetValueForOption(CommandLineOptions.LPSRecordCommandOptions.BrowserOption));
        }

        [Fact]
        public void RecordCommand_RejectsEnablingAutomationReportingWithNativeRecording()
        {
            var root = new RootCommand();
            _ = new RecordCliCommand(root, Mock.Of<ILogger>(), Mock.Of<IRuntimeOperationIdProvider>());

            var result = root.Parse(["record", "--native", "--enable-automation"]);

            Assert.Contains(result.Errors, error => error.Message.Contains("cannot be combined with --native"));
        }

        [Theory]
        [InlineData("--version")]
        [InlineData("--help")]
        [InlineData("-h")]
        [InlineData("-?")]
        public void IsTestExecutionCommand_InformationalOption_ReturnsFalse(string option)
        {
            Assert.False(CommandLineManager.IsTestExecutionCommand([option]));
        }

        [Fact]
        public void IsTestExecutionCommand_RunCommand_ReturnsTrue()
        {
            Assert.True(CommandLineManager.IsTestExecutionCommand(["run", "plan.yaml"]));
        }

        [Theory]
        [InlineData("create")]
        [InlineData("cluster")]
        [InlineData("dashboard")]
        [InlineData("unknown")]
        public void IsTestExecutionCommand_LocalCommand_ReturnsFalse(string command)
        {
            Assert.False(CommandLineManager.IsTestExecutionCommand([command]));
        }

        [Fact]
        public void IsTestExecutionCommand_MasterCommand_ReturnsTrue()
        {
            Assert.True(CommandLineManager.IsTestExecutionCommand(["master", "plan.yaml"]));
        }

        [Fact]
        public void IsTestExecutionCommand_InlineRun_ReturnsTrue()
        {
            Assert.True(CommandLineManager.IsTestExecutionCommand(["--url", "https://example.com", "--requestcount", "1"]));
        }

        [Theory]
        [InlineData("run")]
        [InlineData("master")]
        public void IsTestExecutionCommand_ExecutionCommandHelp_ReturnsFalse(string command)
        {
            Assert.False(CommandLineManager.IsTestExecutionCommand([command, "--help"]));
        }

    }
}