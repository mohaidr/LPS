using LPS.UI.Core.Web.Models;
using LPS.UI.Core.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LPS.UI.Core.Web.Controllers;

[ApiController]
[Route("api/workspace/plan-defaults")]
[Produces("application/json")]
public sealed class WorkspacePlanDefaultsController(IWorkspacePlanDefaultsService defaults) : ControllerBase
{
    /// <summary>Returns the YAML export defaults used to filter advanced configuration previews.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(WorkspacePlanDefaults), 200)]
    public ActionResult<WorkspacePlanDefaults> Get(CancellationToken token) => Ok(defaults.Get(token));
}
