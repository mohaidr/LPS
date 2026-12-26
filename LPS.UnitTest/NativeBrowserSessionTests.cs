using System.Text.Json;
using LPS.UI.Core.Recording;
using Xunit;

namespace LPS.UnitTest
{
    public class NativeBrowserSessionTests
    {
        [Fact]
        public void DebuggingEndpoint_AcceptsOwnedLoopbackBrowserSocket()
        {
            using var version = JsonDocument.Parse(
                """{"webSocketDebuggerUrl":"ws://127.0.0.1:45001/devtools/browser/owned"}""");

            var endpoint = NativeBrowserSession.GetDebuggingEndpoint(version.RootElement, 45001);

            Assert.Equal("ws://127.0.0.1:45001/devtools/browser/owned", endpoint.AbsoluteUri);
        }

        [Theory]
        [InlineData("ws://example.test:45001/devtools/browser/other")]
        [InlineData("ws://127.0.0.1:45002/devtools/browser/other")]
        [InlineData("http://127.0.0.1:45001/devtools/browser/other")]
        [InlineData("ws://127.0.0.1:45001/devtools/page/other")]
        [InlineData("ws://user:invalid@127.0.0.1:45001/devtools/browser/other")]
        public void DebuggingEndpoint_RejectsUnexpectedSocket(string socket)
        {
            using var version = JsonDocument.Parse(JsonSerializer.Serialize(new { webSocketDebuggerUrl = socket }));

            Assert.Throws<InvalidOperationException>(() =>
                NativeBrowserSession.GetDebuggingEndpoint(version.RootElement, 45001));
        }

        [Fact]
        public void DebuggingEndpoint_RejectsMissingSocket()
        {
            using var version = JsonDocument.Parse("{}");

            Assert.Throws<InvalidOperationException>(() =>
                NativeBrowserSession.GetDebuggingEndpoint(version.RootElement, 45001));
        }
    }
}
