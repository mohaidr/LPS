namespace LPS.UI.Core.Web.Models;

/// <summary>A bounded page of workspace metadata and the cursor for the next page.</summary>
public sealed record WorkspacePage<T>(IReadOnlyList<T> Items, int TotalCount, string? NextCursor);
