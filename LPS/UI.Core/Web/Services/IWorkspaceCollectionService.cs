using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspaceCollectionService
{
    Task<WorkspacePage<WorkspaceCollection>> ListAsync(CancellationToken token, int limit = 20,
        string? cursor = null, string? search = null);
    Task<WorkspaceCollection> GetAsync(Guid id, CancellationToken token);
    Task<WorkspaceCollection> SaveAsync(Guid? id, string name, CancellationToken token);
    Task DeleteAsync(Guid id, CancellationToken token);
    Task MovePlanAsync(Guid planId, Guid? collectionId, CancellationToken token);
}
