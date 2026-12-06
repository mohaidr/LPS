namespace LPS.UI.Core.Web.Models;

/// <summary>A workspace-only group of saved test plans.</summary>
public sealed record WorkspaceCollection(Guid Id, string Name, IReadOnlyList<Guid> PlanIds);

/// <summary>The name to use when creating or renaming a collection.</summary>
public sealed record SaveWorkspaceCollectionRequest
{
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(60)]
    public string Name { get; init; } = "";
}

/// <summary>The destination collection for a test; null moves it to Unfiled.</summary>
public sealed record MoveWorkspacePlanRequest
{
    public Guid? CollectionId { get; init; }
}
