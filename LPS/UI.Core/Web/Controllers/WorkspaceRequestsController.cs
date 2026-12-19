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
    /// <summary>Checks one draft request, honoring its before/after expressions and skipIf without saving or starting a load run.</summary>
    [HttpPost("send")]
    [ProducesResponseType(typeof(WorkspaceRequestResult), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<WorkspaceRequestResult>> Send(HttpRequestDto request, CancellationToken token)
        => Ok(await requests.SendAsync(request, token));

    /// <summary>Checks pages in order with iteration/page expressions and skipIf, sharing captures in an isolated session.</summary>
    [HttpPost("sequence")]
    [ProducesResponseType(typeof(IReadOnlyList<WorkspaceRequestResult>), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<IReadOnlyList<WorkspaceRequestResult>>> Sequence(HttpIterationDto iteration, CancellationToken token)
        => Ok(await (sequences ?? throw new InvalidOperationException("Sequence preview is not configured.")).SendAsync(iteration, token));

    /// <summary>Checks draft pages and their expressions using globals, optional environment overrides, and fresh method state.</summary>
    [HttpPost("preview")]
    [ProducesResponseType(typeof(IReadOnlyList<WorkspaceRequestResult>), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<IReadOnlyList<WorkspaceRequestResult>>> Preview(WorkspaceRequestPreview preview, CancellationToken token)
        => Ok(await (sequences ?? throw new InvalidOperationException("Request preview is not configured."))
            .SendAsync(preview, token));
}