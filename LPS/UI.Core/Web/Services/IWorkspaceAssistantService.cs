using System.Text.Json;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspaceAssistantService
{
    Task<(int StatusCode, JsonElement Body)> AskAsync(AskWorkspaceAssistantRequest request, CancellationToken token);
}
