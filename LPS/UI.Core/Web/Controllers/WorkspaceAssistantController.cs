using System.Text.Json;
using LPS.UI.Core.Web.Models;
using LPS.UI.Core.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LPS.UI.Core.Web.Controllers;

[ApiController]
[Route("api/workspace/assistant")]
[Produces("application/json")]
public sealed class WorkspaceAssistantController(IWorkspaceAssistantService assistant) : ControllerBase
{
    /// <summary>Relays explicitly supplied chat data to the fixed online Ask LPS API without reading local Workspace data.</summary>
    [HttpPost("ask")]
    [RequestSizeLimit(WorkspaceAssistantLimits.RequestBytes)]
    [ProducesResponseType(typeof(JsonElement), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 413)]
    [ProducesResponseType(typeof(ProblemDetails), 429)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 503)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<IActionResult> Ask(AskWorkspaceAssistantRequest request, CancellationToken token)
    {
        var (status, body) = await assistant.AskAsync(request, token);
        if (status == 200) return Ok(body);
        var title = body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
            && error.GetString() is { Length: > 0 and <= 2000 } detail ? detail : $"Ask LPS request failed ({status}).";
        return Problem(statusCode: status, title: title);
    }
}
