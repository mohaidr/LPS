using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspaceMetadataStore
{
    Task<WorkspacePage<WorkspaceCollection>> ListCollectionsAsync(int limit, string? cursor, string? search,
        CancellationToken token);
    Task<WorkspacePage<WorkspacePlanSummary>> ListPlansAsync(int limit, string? cursor, string? search,
        Guid? collectionId, bool unfiled, CancellationToken token);
    Task<WorkspacePlanPreviews> PreviewPlansAsync(IReadOnlyList<Guid> collectionIds, string? search, CancellationToken token);
    Task SavePlanAsync(WorkspacePlan plan, CancellationToken token);
    Task DeletePlanAsync(Guid id, CancellationToken token);
    Task<WorkspaceCollection> GetCollectionAsync(Guid id, CancellationToken token);
    Task<WorkspaceCollection> SaveCollectionAsync(Guid? id, string name, CancellationToken token);
    Task DeleteCollectionAsync(Guid id, CancellationToken token);
    Task SetPlanCollectionAsync(Guid planId, Guid? collectionId, CancellationToken token);
    Task<IReadOnlyDictionary<Guid, Guid>> GetMembershipsAsync(CancellationToken token);
    Task<Guid?> GetPlanCollectionAsync(Guid planId, CancellationToken token);
    Task<WorkspacePage<WorkspaceRunSummary>> ListRunsAsync(int limit, string? cursor, string? search, string? status, CancellationToken token);
    Task<WorkspaceRunSummary> GetRunAsync(Guid id, CancellationToken token);
    Task SaveRunAsync(WorkspaceRun run, CancellationToken token);
    Task InterruptRunsAsync(CancellationToken token);
}
