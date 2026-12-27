using LPS.UI.Common.DTOs;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspaceSequenceRequestService
{
    Task<IReadOnlyList<WorkspaceRequestResult>> SendAsync(HttpIterationDto iteration, CancellationToken token, Guid? cookieSession = null);
    Task<IReadOnlyList<WorkspaceRequestResult>> SendAsync(
        HttpIterationDto iteration, IReadOnlyList<VariableDto> variables, CancellationToken token);
    Task<IReadOnlyList<WorkspaceRequestResult>> SendAsync(WorkspaceRequestPreview preview, CancellationToken token, Guid? cookieSession = null);
}
