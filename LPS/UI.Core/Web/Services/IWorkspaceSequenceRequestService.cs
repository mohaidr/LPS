using LPS.UI.Common.DTOs;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspaceSequenceRequestService
{
    Task<IReadOnlyList<WorkspaceRequestResult>> SendAsync(HttpIterationDto iteration, CancellationToken token);
}
