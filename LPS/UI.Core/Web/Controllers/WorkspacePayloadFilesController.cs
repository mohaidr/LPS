using LPS.UI.Core.Web.Models;
using LPS.UI.Core.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LPS.UI.Core.Web.Controllers;

[ApiController]
[Route("api/workspace/payload-files/import")]
[Produces("application/json")]
public sealed class WorkspacePayloadFilesController(IWorkspacePayloadFileService files) : ControllerBase
{
    /// <summary>Imports a payload file for reuse by Test API, saved plans, and load runs.</summary>
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(WorkspacePayloadFileLimits.MaximumBytes + 65536)]
    [ProducesResponseType(typeof(WorkspacePayloadFile), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 413)]
    public async Task<ActionResult<WorkspacePayloadFile>> Import([FromForm] UploadWorkspacePayloadFileRequest request, CancellationToken token)
    {
        if (request.File is null) return Problem(statusCode: 400, title: "Choose a payload file.");
        if (request.File.Length > WorkspacePayloadFileLimits.MaximumBytes)
            return Problem(statusCode: 413, title: "Payload uploads must be no larger than 100 MiB.");
        await using var stream = request.File.OpenReadStream();
        return Ok(await files.ImportAsync(stream, request.File.FileName, token));
    }
}
