using Apis.Models;
using Apis.Services;
using Microsoft.AspNetCore.Mvc;

namespace Apis.Controllers;

[ApiController]
[Route("api/metrics/history")]
public sealed class MetricsHistoryController(
    IMetricsHistoryService history,
    ILogger<MetricsHistoryController> logger) : ControllerBase
{
    /// <summary>Reads retained history without consuming it or broadcasting it to other clients.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(MetricsHistoryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    public async Task<IActionResult> Get([FromQuery] MetricsHistoryRequest request, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            return Ok(await history.GetAsync(request, token));
        }
        catch (MetricsHistoryException exception)
        {
            logger.LogWarning(exception, "Metrics history could not be replayed.");
            return Problem(statusCode: exception.StatusCode, detail: exception.Message);
        }
    }
}
