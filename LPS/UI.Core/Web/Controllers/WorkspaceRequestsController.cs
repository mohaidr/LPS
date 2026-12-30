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
    private const string PreviewCookieHeader = "X-LPS-Preview-Cookies";

    /// <summary>Checks one draft request, honoring its before/after expressions and skipIf without saving or starting a load run.</summary>
    [HttpPost("send")]
    [ProducesResponseType(typeof(WorkspaceRequestResult), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<WorkspaceRequestResult>> Send(HttpRequestDto request, CancellationToken token,
        [FromHeader(Name = PreviewCookieHeader)] Guid? cookieSession = null)
        => Ok(await requests.SendAsync(request, token, cookieSession));

    /// <summary>Checks pages in order with shared captures. A multi-page check returns transport errors alongside other page results.</summary>
    [HttpPost("sequence")]
    [ProducesResponseType(typeof(IReadOnlyList<WorkspaceRequestResult>), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<IReadOnlyList<WorkspaceRequestResult>>> Sequence(HttpIterationDto iteration, CancellationToken token,
        [FromHeader(Name = PreviewCookieHeader)] Guid? cookieSession = null)
        => Ok(await (sequences ?? throw new InvalidOperationException("Sequence preview is not configured.")).SendAsync(iteration, token, cookieSession));

    /// <summary>Checks draft pages with globals and optional environment overrides, returning transport errors per page in multi-page checks.</summary>
    [HttpPost("preview")]
    [ProducesResponseType(typeof(IReadOnlyList<WorkspaceRequestResult>), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 502)]
    [ProducesResponseType(typeof(ProblemDetails), 504)]
    public async Task<ActionResult<IReadOnlyList<WorkspaceRequestResult>>> Preview(WorkspaceRequestPreview preview, CancellationToken token,
        [FromHeader(Name = PreviewCookieHeader)] Guid? cookieSession = null)
        => Ok(await (sequences ?? throw new InvalidOperationException("Request preview is not configured."))
            .SendAsync(preview, token, cookieSession));
}