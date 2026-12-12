using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using LPS.Infrastructure.Common;
using LPS.UI.Common.DTOs;
using LPS.UI.Core.Web.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceRunService : IWorkspaceRunService, IHostedService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly IWorkspacePlanService _plans;
    private readonly WorkspaceOptions _options;
    private readonly ILogger<WorkspaceRunService> _logger;
    private readonly IWorkspaceMetadataStore _metadata;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _directory;
    private Process? _process;
    private WorkspaceRun? _activeRun;
    private Task _completion = Task.CompletedTask;
    private bool _stopRequested;
    private bool _initialized;

    public WorkspaceRunService(IWorkspacePlanService plans, WorkspaceOptions options, ILogger<WorkspaceRunService> logger,
        IWorkspaceMetadataStore metadata)
    {
        _plans = plans;
        _options = options;
        _logger = logger;
        _metadata = metadata;
        _directory = Path.Combine(Path.GetFullPath(options.DataDirectory), "runs");
        Directory.CreateDirectory(_directory);
    }

    public async Task<WorkspacePage<WorkspaceRunSummary>> ListAsync(CancellationToken token, int limit = 20,
        string? cursor = null, string? search = null, string? status = null)
    {
        await EnsureInitializedAsync(token);
        await RefreshActiveRunAsync(token);
        return await _metadata.ListRunsAsync(limit, cursor, search, status, token);
    }

    public async Task<WorkspaceRunDetails> GetAsync(Guid id, CancellationToken token)
    {
        await EnsureInitializedAsync(token);
        await RefreshActiveRunAsync(token);
        var run = await ReadRunAsync(id, token);
        var directory = RunDirectory(id);
        var logs = new List<string>();
        foreach (var name in new[] { "stdout.log", "stderr.log" })
        {
            var path = Path.Combine(directory, name);
            if (!File.Exists(path))
                continue;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            logs.AddRange((await reader.ReadToEndAsync(token)).Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(300));
        }
        var metrics = new List<WorkspaceMetric>();
        var metricDirectory = Path.Combine(directory, "Metrics");
        if (!IsActive(run.State) && Directory.Exists(metricDirectory))
        {
            foreach (var path in Directory.EnumerateFiles(metricDirectory, "*.json", SearchOption.AllDirectories))
            {
                if (Path.GetFileNameWithoutExtension(path).Contains("_Windowed_", StringComparison.Ordinal))
                    continue;
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, token));
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                    metrics.Add(new WorkspaceMetric($"{Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileNameWithoutExtension(path)}", root[root.GetArrayLength() - 1].Clone()));
            }
        }
        return new WorkspaceRunDetails(run, logs.OrderBy(line => line, StringComparer.Ordinal).TakeLast(300).ToArray(), metrics);
    }

    public async Task<Stream> OpenLogAsync(Guid id, CancellationToken token)
    {
        await EnsureInitializedAsync(token);
        await RefreshActiveRunAsync(token);
        var run = await _metadata.GetRunAsync(id, token);
        if (IsActive(run.State))
            throw new InvalidOperationException("The LPS log is available to download after the run finishes finalizing.");

        var directory = Path.GetFullPath(RunDirectory(id));
        var settingsPath = Path.Combine(directory, "settings.json");
        if (!File.Exists(settingsPath))
            throw new KeyNotFoundException("The saved log configuration is unavailable for this run.");
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath, token));
        var logger = settings.RootElement.GetProperty("LPSAppSettings").GetProperty("FileLogger");
        if (logger.TryGetProperty("DisableFileLogging", out var disabled) && disabled.ValueKind == JsonValueKind.True)
            throw new KeyNotFoundException("File logging was disabled for this run.");
        var configuredPath = logger.TryGetProperty("LogFilePath", out var configured) ? configured.GetString() : null;
        var path = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine("logs", "lps-logs.log") : configuredPath, directory);
        if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This run's LPS log is stored outside its run directory. Open the configured log file locally.");
        token.ThrowIfCancellationRequested();
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            throw new KeyNotFoundException("No LPS log file is available for this run.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new KeyNotFoundException("No LPS log file is available for this run.");
        }
    }

    public async Task<WorkspaceRun> StartAsync(Guid planId, CancellationToken token, IReadOnlyList<string>? roundNames = null,
        string? environmentName = null)
    {
        await EnsureInitializedAsync(token);
        await _gate.WaitAsync(token);
        try
        {
            if (_process != null)
                throw new InvalidOperationException("A run is already active. Stop it or wait for completion.");
            var saved = await _plans.GetAsync(planId, token);
            var environment = WorkspaceEnvironmentSelection.Select(saved.Plan, environmentName);
            string[]? selectedRounds = null;
            if (roundNames != null)
            {
                if (roundNames.Count == 0 || roundNames.Any(string.IsNullOrWhiteSpace))
                    throw new ArgumentException("Select at least one round with a non-empty name.", nameof(roundNames));
                var requested = new HashSet<string>(roundNames, StringComparer.OrdinalIgnoreCase);
                if (requested.Any(name => !saved.Plan.Rounds.Any(round => string.Equals(round.Name, name, StringComparison.OrdinalIgnoreCase))))
                    throw new ArgumentException("One or more selected rounds no longer exist in this plan. Refresh the plan and select again.", nameof(roundNames));
                selectedRounds = saved.Plan.Rounds.Where(round => requested.Contains(round.Name)).Select(round => round.Name).ToArray();
            }
            if (!File.Exists(_options.RunnerAssemblyPath))
                throw new InvalidOperationException("The LPS runner is not available.");

            var id = Guid.NewGuid();
            var directory = RunDirectory(id);
            Directory.CreateDirectory(directory);
            var planPath = Path.Combine(directory, "plan.json");
            await File.WriteAllTextAsync(planPath, SerializationHelper.Serialize(saved.Plan), token);
            var port = GetAvailablePort();
            var grpcPort = GetAvailablePort();
            while (grpcPort == port)
                grpcPort = GetAvailablePort();
            var settingsPath = await WriteSettingsAsync(directory, port, grpcPort, token);
            var run = new WorkspaceRun(id, planId, saved.Plan.Name, "Preparing", DateTimeOffset.UtcNow, null, null, port,
                saved.Plan, selectedRounds, environment?.Name);
            await SaveRunAsync(run, token);

            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(_options.RunnerAssemblyPath);
            start.ArgumentList.Add("run");
            start.ArgumentList.Add(planPath);
            foreach (var roundName in selectedRounds ?? [])
                start.ArgumentList.Add($"--roundname={roundName}");
            if (environment != null)
                start.ArgumentList.Add($"--environment={environment.Name}");
            start.Environment["LPS_SETTINGS_FILE"] = settingsPath;
            start.Environment["LPS_WORKSPACE_RUN"] = directory;
            start.Environment["NO_COLOR"] = "1";
            var process = new Process { StartInfo = start };
            try
            {
                process.Start();
            }
            catch
            {
                process.Dispose();
                await SaveRunAsync(run with { State = "Failed", FinishedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
                throw;
            }
            _process = process;
            _activeRun = run;
            _stopRequested = false;
            _completion = MonitorAsync(process, run);
            return run;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<WorkspaceRun> StopAsync(Guid id, CancellationToken token)
    {
        await EnsureInitializedAsync(token);
        await _gate.WaitAsync(token);
        try
        {
            if (_activeRun?.Id != id || _process == null || _process.HasExited)
            {
                await ReadRunAsync(id, token);
                throw new InvalidOperationException("This run is no longer active.");
            }
            if (!_stopRequested)
            {
                await _process.StandardInput.WriteLineAsync("stop".AsMemory(), token);
                await _process.StandardInput.FlushAsync(token);
                _stopRequested = true;
                _activeRun = _activeRun with { State = "Stopping" };
                await SaveRunAsync(_activeRun, token);
            }
            return _activeRun;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task MonitorAsync(Process process, WorkspaceRun run)
    {
        var directory = RunDirectory(run.Id);
        try
        {
            await Task.WhenAll(
                CaptureOutputAsync(process.StandardOutput, Path.Combine(directory, "stdout.log"), run.Plan),
                CaptureOutputAsync(process.StandardError, Path.Combine(directory, "stderr.log"), run.Plan),
                process.WaitForExitAsync());
            await _gate.WaitAsync();
            try
            {
                var failed = process.ExitCode != 0 || File.Exists(Path.Combine(directory, "failed"))
                    || !Directory.Exists(Path.Combine(directory, "Metrics"));
                var completed = run with
                {
                    State = _stopRequested ? "Cancelled" : failed ? "Failed" : "Completed",
                    FinishedAt = DateTimeOffset.UtcNow,
                    ExitCode = process.ExitCode
                };
                await SaveRunAsync(completed, CancellationToken.None);
                _activeRun = null;
                _process = null;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to retain workspace run {RunId}", run.Id);
            await _gate.WaitAsync();
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                _activeRun = null;
                _process = null;
                await SaveRunAsync(run with { State = "Failed", FinishedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            process.Dispose();
        }
    }

    private static async Task CaptureOutputAsync(StreamReader source, string path, PlanDto plan)
    {
        var secrets = plan.Rounds.SelectMany(round => round.Iterations).Concat(plan.Iterations)
            .SelectMany(iteration => iteration.Requests)
            .SelectMany(request => request.HttpHeaders ?? new Dictionary<string, string>())
            .Where(header => new[] { "authorization", "cookie", "key", "token", "secret" }
                .Any(word => header.Key.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .Select(header => header.Value).Where(value => !string.IsNullOrEmpty(value)).Distinct().ToArray();
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        await using var writer = new StreamWriter(file) { AutoFlush = true };
        var written = 0;
        while (await source.ReadLineAsync() is { } line)
        {
            foreach (var secret in secrets)
                line = line.Replace(secret, "[redacted]", StringComparison.Ordinal);
            if (written < 2_000_000)
            {
                var text = $"{DateTimeOffset.UtcNow:O} {line[..Math.Min(line.Length, 4000)]}";
                await writer.WriteLineAsync(text);
                written += text.Length;
            }
        }
    }

    private async Task<WorkspaceRun> ReadRunAsync(Guid id, CancellationToken token)
    {
        var summary = await _metadata.GetRunAsync(id, token);
        var path = Path.Combine(RunDirectory(id), "plan.json");
        if (!File.Exists(path))
            throw new KeyNotFoundException("The run's saved plan is unavailable.");
        var plan = JsonSerializer.Deserialize<PlanDto>(await File.ReadAllTextAsync(path, token), JsonOptions)
            ?? throw new InvalidDataException("The run's saved plan is empty.");
        return new(summary.Id, summary.PlanId, summary.Name, summary.State, summary.StartedAt, summary.FinishedAt,
            summary.ExitCode, summary.DashboardPort, plan, summary.RoundNames, summary.EnvironmentName);
    }

    private Task SaveRunAsync(WorkspaceRun run, CancellationToken token) => _metadata.SaveRunAsync(run, token);

    private async Task EnsureInitializedAsync(CancellationToken token)
    {
        if (_initialized) return;
        await _gate.WaitAsync(token);
        try
        {
            if (_initialized) return;
            await _metadata.InterruptRunsAsync(token);
            _initialized = true;
        }
        finally { _gate.Release(); }
    }

    private async Task RefreshActiveRunAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_activeRun == null) return;
            var path = Path.Combine(RunDirectory(_activeRun.Id), "state");
            if (!File.Exists(path)) return;
            var state = (await File.ReadAllTextAsync(path, token)).Trim();
            if (state != _activeRun.State && (state == "Finalizing" || _activeRun.State == "Preparing" && state == "Running"))
            {
                var updated = _activeRun with { State = state };
                await SaveRunAsync(updated, token);
                _activeRun = updated;
            }
        }
        finally { _gate.Release(); }
    }

    internal static async Task<string> WriteSettingsAsync(string directory, int port, int grpcPort, CancellationToken token, string? sourcePath = null)
    {
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(sourcePath ?? AppConstants.AppSettingsFileLocation, token))!;
        var app = settings["LPSAppSettings"]!;
        var dashboard = app["Dashboard"] ??= new JsonObject();
        dashboard["BuiltInDashboard"] = false;
        dashboard["Port"] = port;
        dashboard["RefreshRate"] ??= 3;
        app["Cluster"] = new JsonObject
        {
            ["MasterNodeIP"] = "127.0.0.1", ["MasterNodePort"] = grpcPort,
            ["ExpectedNumberOfWorkers"] = 0, ["MasterNodeIsWorker"] = true
        };
        var path = Path.Combine(directory, "settings.json");
        await File.WriteAllTextAsync(path, settings.ToJsonString(), token);
        return path;
    }

    private string RunDirectory(Guid id) => Path.Combine(_directory, id.ToString());

    internal static bool IsActive(string state) => state is "Preparing" or "Running" or "Stopping" or "Finalizing";

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    Task IHostedService.StartAsync(CancellationToken token) => EnsureInitializedAsync(token);

    async Task IHostedService.StopAsync(CancellationToken token)
    {
        var run = _activeRun;
        if (run == null)
            return;
        try
        {
            await StopAsync(run.Id, token);
            await _completion.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            if (_process is { HasExited: false } process)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            await _completion.WaitAsync(token);
        }
    }
}