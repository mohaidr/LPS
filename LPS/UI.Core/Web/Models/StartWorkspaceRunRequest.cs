namespace LPS.UI.Core.Web.Models;

/// <summary>Starts a saved plan with optional round selection and environment overrides. A null environment uses globals only.</summary>
public sealed record StartWorkspaceRunRequest(Guid PlanId, IReadOnlyList<string>? RoundNames = null, string? EnvironmentName = null);