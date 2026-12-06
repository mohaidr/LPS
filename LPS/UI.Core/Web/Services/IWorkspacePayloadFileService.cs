using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspacePayloadFileService
{
    Task<WorkspacePayloadFile> ImportAsync(Stream stream, string fileName, CancellationToken token);
}
