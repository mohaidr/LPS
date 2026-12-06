using LPS.UI.Core.Web.Models;
using LPS.UI.Core.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LPS.UI.Core.Web.Controllers;

[ApiController]
[Route("api/workspace/certificates")]
[Produces("application/json")]
public sealed class WorkspaceCertificatesController(IWorkspaceCertificateService certificates) : ControllerBase
{
    /// <summary>Copies a client certificate into local Workspace storage for request authentication.</summary>
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(WorkspaceCertificateLimits.MaximumBytes + 65536)]
    [ProducesResponseType(typeof(WorkspaceCertificate), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 400)]
    [ProducesResponseType(typeof(ProblemDetails), 413)]
    public async Task<ActionResult<WorkspaceCertificate>> Upload([FromForm] UploadWorkspaceCertificateRequest request, CancellationToken token)
    {
        if (request.Certificate is null || request.Certificate.Length == 0)
            return Problem(statusCode: 400, title: "Choose a certificate file.");
        if (request.Certificate.Length > WorkspaceCertificateLimits.MaximumBytes)
            return Problem(statusCode: 413, title: "Certificate files must be no larger than 1 MiB.");
        await using var stream = request.Certificate.OpenReadStream();
        return Ok(await certificates.ImportAsync(stream, request.Certificate.FileName, request.Password, token));
    }
}
