using LPS.UI.Common.DTOs;
using LPS.UI.Core.Web.Models;
using LPS.UI.Core.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LPS.UI.Core.Web.Controllers;

[ApiController]
[Route("api/workspace/requests")]
[Produces("application/json")]
public sealed class WorkspaceRequestsController(IWorkspaceRequestService requests, IWorkspaceSequenceRequestService? sequences = null) : ControllerBase
{
    /// <summary>Sends one draft HTTP request without saving a plan or starting a load run.</summary>
    [HttpPost("send")]
    [ProducesResponseType(typeof(WorkspaceRequestResult), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<WorkspaceRequestResult>> Send(HttpRequestDto request, CancellationToken token)
        => Ok(await requests.SendAsync(request, token));

    /// <summary>Sends each page once in order, sharing captured responses within an isolated preview session.</summary>
    [HttpPost("sequence")]
    [ProducesResponseType(typeof(IReadOnlyList<WorkspaceRequestResult>), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<IReadOnlyList<WorkspaceRequestResult>>> Sequence(HttpIterationDto iteration, CancellationToken token)
        => Ok(await (sequences ?? throw new InvalidOperationException("Sequence preview is not configured.")).SendAsync(iteration, token));

    /// <summary>Previews draft pages using globals and optional environment overrides with fresh method state.</summary>
    [HttpPost("preview")]
    [ProducesResponseType(typeof(IReadOnlyList<WorkspaceRequestResult>), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<IReadOnlyList<WorkspaceRequestResult>>> Preview(WorkspaceRequestPreview preview, CancellationToken token)
        => Ok(await (sequences ?? throw new InvalidOperationException("Request preview is not configured."))
            .SendAsync(preview, token));
}