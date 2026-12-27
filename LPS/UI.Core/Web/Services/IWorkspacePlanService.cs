using LPS.UI.Common.DTOs;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspacePlanService
{
    Task<WorkspacePage<WorkspacePlanSummary>> ListAsync(CancellationToken token, int limit = 20,
        string? cursor = null, string? search = null, Guid? collectionId = null, bool unfiled = false);
    Task<WorkspacePlanPreviews> PreviewAsync(IReadOnlyList<Guid> collectionIds, string? search, CancellationToken token);
    Task<WorkspacePlan> GetAsync(Guid id, CancellationToken token);
    Task<WorkspacePlan> SaveAsync(Guid? id, PlanDto plan, CancellationToken token,
        IReadOnlyList<WorkspaceDisabledHeaders>? disabledHeaders = null);
    Task DeleteAsync(Guid id, CancellationToken token);
}