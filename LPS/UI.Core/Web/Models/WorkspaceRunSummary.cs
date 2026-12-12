namespace LPS.UI.Core.Web.Models;

/// <summary>Run history metadata, without its plan snapshot, logs, or metric files.</summary>
public sealed record WorkspaceRunSummary(Guid Id, Guid PlanId, string Name, string State,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int? ExitCode, int DashboardPort,
    IReadOnlyList<string>? RoundNames, string? EnvironmentName);
