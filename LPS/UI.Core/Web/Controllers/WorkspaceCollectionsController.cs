using LPS.UI.Core.Web.Models;
using LPS.UI.Core.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace LPS.UI.Core.Web.Controllers;

[ApiController]
[Route("api/workspace/collections")]
[Produces("application/json")]
public sealed class WorkspaceCollectionsController(IWorkspaceCollectionService collections) : ControllerBase
{
    /// <summary>Lists collections and their test memberships.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<WorkspaceCollection>>> List(CancellationToken token)
        => Ok(await collections.ListAsync(token));

    /// <summary>Gets a collection.</summary>
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<WorkspaceCollection>> Get(Guid id, CancellationToken token)
        => Ok(await collections.GetAsync(id, token));

    /// <summary>Creates an empty collection.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(WorkspaceCollection), 201)]
    public async Task<ActionResult<WorkspaceCollection>> Create(SaveWorkspaceCollectionRequest request, CancellationToken token)
    {
        var saved = await collections.SaveAsync(null, request.Name, token);
        return CreatedAtAction(nameof(Get), new { id = saved.Id }, saved);
    }

    /// <summary>Renames a collection without changing its tests.</summary>
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<WorkspaceCollection>> Update(Guid id, SaveWorkspaceCollectionRequest request, CancellationToken token)
        => Ok(await collections.SaveAsync(id, request.Name, token));

    /// <summary>Removes a collection, leaving its tests and run history intact.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(204)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken token)
    {
        await collections.DeleteAsync(id, token);
        return NoContent();
    }

    /// <summary>Moves a saved test into one collection, or to Unfiled when the destination is null.</summary>
    [HttpPut("membership/{planId:guid}")]
    public async Task<ActionResult<IReadOnlyList<WorkspaceCollection>>> Move(Guid planId, MoveWorkspacePlanRequest request, CancellationToken token)
        => Ok(await collections.MovePlanAsync(planId, request.CollectionId, token));
}
