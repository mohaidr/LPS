namespace LPS.UI.Core.Web.Models;

/// <summary>Saved plan metadata without the request definition.</summary>
public sealed record WorkspacePlanSummary(Guid Id, DateTimeOffset UpdatedAt, string Name, Guid? CollectionId);

/// <summary>The first 20 plans in a collection, or in Unfiled when the collection ID is null.</summary>
public sealed record WorkspacePlanPreview(Guid? CollectionId, IReadOnlyList<WorkspacePlanSummary> Items, int TotalCount);

/// <summary>Bounded sidebar previews and the total number of saved plans.</summary>
public sealed record WorkspacePlanPreviews(IReadOnlyList<WorkspacePlanPreview> Groups, int TotalCount);
