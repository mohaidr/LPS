namespace LPS.UI.Core.Web.Models;

/// <summary>Disabled header rows for one request, stored separately from the runnable plan.</summary>
public sealed record WorkspaceDisabledHeaders(int? RoundIndex, int IterationIndex, int? RequestIndex,
    IReadOnlyDictionary<string, string> Headers);
