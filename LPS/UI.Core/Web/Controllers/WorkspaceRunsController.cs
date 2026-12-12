using LPS.UI.Core.Web.Models;
using LPS.UI.Core.Web.Services;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;

namespace LPS.UI.Core.Web.Controllers;

[ApiController]
[Route("api/workspace/runs")]
[Produces("application/json")]
public sealed class WorkspaceRunsController(IWorkspaceRunService runs) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<WorkspacePage<WorkspaceRunSummary>>> List(CancellationToken token,
        [FromQuery, Range(1, 50)] int limit = 20, [FromQuery] string? cursor = null, [FromQuery] string? search = null,
        [FromQuery, RegularExpression("Preparing|Running|Stopping|Finalizing|Completed|Failed|Cancelled|Interrupted")] string? status = null)
        => Ok(await runs.ListAsync(token, limit, cursor, search, status));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<WorkspaceRunDetails>> Get(Guid id, CancellationToken token)
        => Ok(await runs.GetAsync(id, token));

    /// <summary>Downloads the completed run's engine log without loading it into the results response.</summary>
    [HttpGet("{id:guid}/log")]
    [Produces("text/plain")]
    [ProducesResponseType(typeof(FileStreamResult), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 409)]
    public async Task<FileStreamResult> Log(Guid id, CancellationToken token)
        => File(await runs.OpenLogAsync(id, token), "text/plain; charset=utf-8", $"lps-{id}.log");

    [HttpPost]
    [ProducesResponseType(typeof(WorkspaceRun), 201)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    public async Task<ActionResult<WorkspaceRun>> Start(StartWorkspaceRunRequest request, CancellationToken token)
    {
        var run = await runs.StartAsync(request.PlanId, token, request.RoundNames, request.EnvironmentName);
        return CreatedAtAction(nameof(Get), new { id = run.Id }, run);
    }

    [HttpPost("{id:guid}/stop")]
    [ProducesResponseType(typeof(WorkspaceRun), 202)]
    public async Task<ActionResult<WorkspaceRun>> Stop(Guid id, CancellationToken token)
        => AcceptedAtAction(nameof(Get), new { id }, await runs.StopAsync(id, token));
}