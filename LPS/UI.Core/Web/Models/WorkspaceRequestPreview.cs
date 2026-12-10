using LPS.UI.Common.DTOs;

namespace LPS.UI.Core.Web.Models;

/// <summary>Draft pages and global/environment definitions to evaluate in a fresh preview. A null environment uses globals only.</summary>
public sealed record WorkspaceRequestPreview(HttpIterationDto Iteration, IReadOnlyList<VariableDto>? Variables = null,
    IReadOnlyList<EnvironmentDto>? Environments = null, string? EnvironmentName = null);
