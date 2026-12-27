using LPS.UI.Common.DTOs;
using System.Text.Json.Serialization;

namespace LPS.UI.Core.Web.Models;

/// <summary>A saved plan and its workspace identity.</summary>
public sealed record WorkspacePlan(Guid Id, DateTimeOffset UpdatedAt, PlanDto Plan, Guid? CollectionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<WorkspaceDisabledHeaders>? DisabledHeaders = null);