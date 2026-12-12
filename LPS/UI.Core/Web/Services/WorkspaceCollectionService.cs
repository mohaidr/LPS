using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceCollectionService(IWorkspaceMetadataStore metadata)
    : IWorkspaceCollectionService
{
    public Task<WorkspacePage<WorkspaceCollection>> ListAsync(CancellationToken token, int limit = 20,
        string? cursor = null, string? search = null)
        => metadata.ListCollectionsAsync(limit, cursor, search, token);

    public Task<WorkspaceCollection> GetAsync(Guid id, CancellationToken token) => metadata.GetCollectionAsync(id, token);

    public Task<WorkspaceCollection> SaveAsync(Guid? id, string name, CancellationToken token)
    {
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > 60)
            throw new ArgumentException("Enter a collection name between 1 and 60 characters.");
        return metadata.SaveCollectionAsync(id, name, token);
    }

    public Task DeleteAsync(Guid id, CancellationToken token) => metadata.DeleteCollectionAsync(id, token);

    public Task MovePlanAsync(Guid planId, Guid? collectionId, CancellationToken token)
        => metadata.SetPlanCollectionAsync(planId, collectionId, token);
}
