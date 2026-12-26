#nullable enable
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LPS.Domain.Common.Interfaces;
using Microsoft.Playwright;

namespace LPS.UI.Core.Recording
{
    internal sealed class NativeBrowserSession : IAsyncDisposable
    {
        private readonly string _profilePath;
        private readonly string _startupUrl;
        private readonly ILogger _logger;
        private readonly string _operationId;
        private Process? _process;
        private IBrowser? _browser;
        private bool _disposed;

        private NativeBrowserSession(string profilePath, ILogger logger, string operationId)
        {
            _profilePath = profilePath;
            _startupUrl = new Uri(Path.Combine(profilePath, "startup.html")).AbsoluteUri;
            _logger = logger;
            _operationId = operationId;
        }

        public IBrowser Browser => _browser ?? throw new InvalidOperationException("Native browser is not connected.");

        public static async Task<NativeBrowserSession> StartAsync(
            IPlaywright playwright, string? channel, ILogger logger, string operationId,
            CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("The native recording prototype currently supports Windows only. Omit --native to use the existing recorder.");

            var executable = ResolveExecutable(playwright, channel);
            var session = new NativeBrowserSession(
                Directory.CreateTempSubdirectory("lps-native-record-").FullName, logger, operationId);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await File.WriteAllTextAsync(Path.Combine(session._profilePath, "startup.html"),
                    "<html><head><title>LPS recording startup</title></head><body></body></html>", startup.Token);
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();

                var startInfo = new ProcessStartInfo(executable) { UseShellExecute = false };
                startInfo.ArgumentList.Add($"--user-data-dir={session._profilePath}");
                startInfo.ArgumentList.Add($"--remote-debugging-port={port}");
                startInfo.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
                startInfo.ArgumentList.Add("--no-first-run");
                startInfo.ArgumentList.Add("--no-default-browser-check");
                startInfo.ArgumentList.Add(session._startupUrl);
                session._process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("Could not start the native recording browser.");

                using var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false
                }) { Timeout = TimeSpan.FromSeconds(1) };
                var endpoint = $"http://127.0.0.1:{port}";
                while (true)
                {
                    startup.Token.ThrowIfCancellationRequested();
                    try
                    {
                        using var response = await client.GetAsync($"{endpoint}/json/list", startup.Token);
                        response.EnsureSuccessStatusCode();
                        using var targets = JsonDocument.Parse(await response.Content.ReadAsStringAsync(startup.Token));
                        if (targets.RootElement.ValueKind != JsonValueKind.Array)
                            throw new InvalidOperationException("Native browser returned an invalid target list.");

                        // Verify the owned startup page before attaching to a port that could have been claimed by another process.
                        if (targets.RootElement.EnumerateArray().Any(target =>
                            target.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String &&
                            url.GetString() == session._startupUrl))
                        {
                            using var versionResponse = await client.GetAsync($"{endpoint}/json/version", startup.Token);
                            versionResponse.EnsureSuccessStatusCode();
                            using var version = JsonDocument.Parse(await versionResponse.Content.ReadAsStringAsync(startup.Token));
                            var socket = GetDebuggingEndpoint(version.RootElement, port);
                            session._browser = await playwright.Chromium.ConnectOverCDPAsync(socket.AbsoluteUri,
                                new BrowserTypeConnectOverCDPOptions { Timeout = 10_000 }).WaitAsync(startup.Token);
                            return session;
                        }
                    }
                    catch (System.Net.Http.HttpRequestException ex) when (ex.InnerException is SocketException)
                    {
                        // The native browser has not opened its local endpoint yet.
                    }
                    catch (OperationCanceledException) when (!startup.IsCancellationRequested)
                    {
                        // Retry an individual endpoint timeout within the bounded startup period.
                    }
                    await Task.Delay(100, startup.Token);
                }
            }
            catch (Exception ex)
            {
                await session.DisposeAsync();
                if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                    throw new TimeoutException("The native recording browser did not become ready within 20 seconds.", ex);
                throw;
            }
        }

        internal static Uri GetDebuggingEndpoint(JsonElement version, int port)
        {
            if (!version.TryGetProperty("webSocketDebuggerUrl", out var value) ||
                value.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(value.GetString(), UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != "ws" || endpoint.Host != "127.0.0.1" || endpoint.Port != port ||
                endpoint.UserInfo.Length != 0 || !endpoint.AbsolutePath.StartsWith("/devtools/browser/", StringComparison.Ordinal))
                throw new InvalidOperationException("Native browser returned an unexpected debugging endpoint.");
            return endpoint;
        }

        public async Task CloseStartupPageAsync()
        {
            foreach (var page in Browser.Contexts.SelectMany(context => context.Pages))
            {
                if (page.Url == _startupUrl && !page.IsClosed)
                {
                    try { await page.CloseAsync(); }
                    catch (PlaywrightException) when (page.IsClosed) { }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_browser?.IsConnected == true)
                {
                    var session = await _browser.NewBrowserCDPSessionAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    try { await session.SendAsync("Browser.close").WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (PlaywrightException) when (!_browser.IsConnected) { }
                }
            }
            catch (PlaywrightException) when (_browser?.IsConnected != true) { }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                _logger.Log(_operationId, $"Could not close the native recording browser gracefully: {ex.Message}", LPSLoggingLevel.Warning);
            }
            finally
            {
                if (_process != null)
                {
                    try
                    {
                        if (!_process.HasExited)
                        {
                            try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                            catch (TimeoutException)
                            {
                                _logger.Log(_operationId, $"Stopping the owned native recording browser (PID {_process.Id}) after its shutdown timed out.", LPSLoggingLevel.Warning);
                                _process.Kill(entireProcessTree: true);
                                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                            }
                        }
                    }
                    finally { _process.Dispose(); }
                }
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        Directory.Delete(_profilePath, recursive: true);
                        break;
                    }
                    catch (IOException) when (attempt < 3) { await Task.Delay(250); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.Log(_operationId, $"Could not remove the temporary native recording profile '{_profilePath}': {ex.Message}", LPSLoggingLevel.Warning);
                        break;
                    }
                }
            }
        }

        private static string ResolveExecutable(IPlaywright playwright, string? channel)
        {
            if (channel == null)
            {
                var executable = playwright.Chromium.ExecutablePath;
                if (!File.Exists(executable))
                    throw new PlaywrightException($"Executable doesn't exist at {executable}");
                return executable;
            }
            var relativePath = channel switch
            {
                "chrome" => Path.Combine("Google", "Chrome", "Application", "chrome.exe"),
                "msedge" => Path.Combine("Microsoft", "Edge", "Application", "msedge.exe"),
                _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "Unsupported native recording browser.")
            };
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };
            return roots.Select(root => Path.Combine(root, relativePath)).FirstOrDefault(File.Exists)
                ?? throw new PlaywrightException($"Executable doesn't exist for installed browser '{channel}'.");
        }
    }
}
